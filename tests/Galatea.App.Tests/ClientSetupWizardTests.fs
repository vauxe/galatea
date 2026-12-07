module Galatea.App.ClientSetupWizardTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.Common
open Galatea.App.Common.ChatGptLocal
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tui.SetupWizard

let private initial = SettingsFixtures.unconfigured

let private choose preset =
    Msg.SelectProvider(ProviderChoice.Preset preset)

let private edit field text =
    Msg.Edit(field, (TextEditor text).MoveDocumentEnd())

[<NoComparison>]
type private WizardScenario =
    {
        model: SetupWizard.Model
        data: SetupWizard.Data
    }

    member this.step = this.model.step
    member this.baseline = SetupWizard.baseline this.data this.model
    member this.preferences = this.data.preferences
    member this.packs = this.data.packs

    member this.providers =
        match this.model.step with
        | Provider form -> form
        | _ -> this.model.providerDraft.Value

    member this.packScan = this.model.packScan
    member this.packDiagnostics = this.model.packDiagnostics
    member this.error = this.model.error
    member this.feedback = this.model.feedback
    member this.loading = this.model.loading
    member this.companionSync = this.model.companionSync
    member this.copyAttempt = this.model.copyAttempt
    member this.restart = this.model.restart

let private startScenario attached preferences settings =
    let data: SetupWizard.Data =
        {
            settings = settings
            preferences = preferences
            packs = []

        }

    let model, effects = SetupWizard.start attached data
    { model = model; data = data }, effects

let private advanceWizard message (wizard: WizardScenario) =
    let model, data, work, outcome = SetupWizard.update wizard.data message wizard.model

    let next =
        if obj.ReferenceEquals(model, wizard.model) && data = wizard.data then
            wizard
        else
            { model = model; data = data }

    next, work, outcome

let private renderScenario palette dispatch (wizard: WizardScenario) columns rows layout stage =
    SetupWizardView.render wizard.data palette dispatch wizard.model columns rows layout stage

let private renderScenarioGallery tileFrame palette dispatch (wizard: WizardScenario) columns rows layout stage =
    SetupWizardView.renderWithGallery id tileFrame wizard.data palette dispatch wizard.model columns rows layout stage

let private focusScenario (wizard: WizardScenario) =
    SetupWizard.focusKey wizard.data wizard.model

let private previewScenario (wizard: WizardScenario) =
    SetupWizard.preview wizard.data wizard.model

let private scenario (snapshot: ClientSnapshot) =
    {
        model = snapshot.setup.Value
        data = snapshot.setupData
    }

let private attachWizard (wizard: WizardScenario) (snapshot: ClientSnapshot) =
    { snapshot with
        conversationDefaults = wizard.data.settings
        preferences = wizard.data.preferences
        companionPacks = wizard.data.packs
    }
    |> PanelRouter.openPanel (PanelPage.Setup wizard.model)

let private stepIndex (wizard: WizardScenario) = SetupWizard.stepNumber wizard.model

let private focusTransition message (previous: WizardScenario option) (next: WizardScenario) =
    SetupWizard.focusAfter next.data message (previous |> Option.map _.model) next.model

let private modelOptions (wizard: WizardScenario) form =
    SetupWizard.modelCandidates wizard.data wizard.model form

let private resolvedModelOf (wizard: WizardScenario) form =
    SetupWizard.resolvedModel wizard.data wizard.model form

let private updatePreferences change (wizard: WizardScenario) =
    { wizard with
        data =
            { wizard.data with
                preferences = change wizard.data.preferences
            }
    }

let private withPacks packs (wizard: WizardScenario) =
    { wizard with
        data = { wizard.data with packs = packs }
    }

let private updateWizard change (wizard: WizardScenario) =
    { wizard with
        model = change wizard.model
    }

let private prepareWizardFrame
    (director: AvatarDirectorRunner)
    width
    height
    palette
    companion
    drawing
    dispatch
    state
    wizard
    =
    let snapshot = attachWizard wizard state

    if drawing then
        SetupWizardRunner.prepare
            width
            height
            palette
            companion
            (director.Publish(DirectorInput.project snapshot))
            wizard.data
            wizard.model

    SetupWizardRunner.view id width height palette companion dispatch wizard.data wizard.model

let private step message wizard =
    let next, _, _ = advanceWizard message wizard
    next

let private skipCharacter wizard =
    match advanceWizard Msg.SkipCharacter wizard with
    | saving, [ Effect.SaveCompanion(id, _, options) ], Continue ->
        step
            (Msg.CompanionSaved(
                id,
                Ok
                    { wizard.preferences with
                        companion = options
                    }
            ))
            saving
    | _ -> failtest "Expected a text-only preference save"

let private enter baseline =
    startScenario true ClientPreferences.defaults (Some baseline)
    |> fst
    |> skipCharacter

let private saveWith message wizard =
    let pending =
        match advanceWizard message wizard with
        | writing, [ Effect.WriteKey(id, name, _) ], Continue ->
            advanceWizard (Msg.KeyWritten(id, Ok($"/private/%s{name}.key"))) writing
        | result -> result

    match pending with
    | next, [ Effect.Save(id, version, sections, _) ], Continue -> next, id, (version, sections)
    | _ -> failtest "Expected a model save"

let private save = saveWith Msg.Advance

let private apiModel baseline =
    enter baseline
    |> step (choose ProviderPresets.anthropic)
    |> step Msg.Advance
    |> step (edit Field.Key "fixture")
    |> step Msg.Advance

let private completeModelDiscovery slugs (wizard: WizardScenario) =
    let models =
        [ for slug in slugs -> SettingsFixtures.availableModel slug slug None None ]

    match wizard.step with
    | Model {
                discovery = Some(AvailableModelState.Loading(id, _))
            } -> step (Msg.ModelsLoaded(id, Ok models)) wizard
    | _ -> failtest "Expected model discovery"

let private expectModelDraft query selected model (wizard: WizardScenario) =
    match wizard.step with
    | Model({ save = Editing } as form) ->
        Expect.equal
            (form.query.Text, form.selected, resolvedModelOf wizard form)
            (query, selected, model)
            "model draft"
    | _ -> failtest "Expected the model editor"

let private registration state : LocalStatus =
    {
        state = state
        email = Some "tester@example.test"
    }

let private chatSettings (state: ClientSnapshot) =
    { state with
        conversationDefaults = Some initial
    }

let private apply event state =
    ClientTransition.update 1500L event state

let private act action = apply (ClientEvent.Act action) >> fst

let private send message =
    apply (ClientEvent.Setup message) >> fst

let private skipInClient state =
    match apply (ClientEvent.Setup Msg.SkipCharacter) state with
    | saving, [ ClientEffect.Setup(Effect.SaveCompanion(id, _, options)) ] ->
        send
            (Msg.CompanionSaved(
                id,
                Ok
                    { state.preferences with
                        companion = options
                    }
            ))
            saving
    | _ -> failtest "Expected a text-only preference save"

let private modelSaved state =
    let opened = act ClientAction.OpenSetup state

    let editing =
        (if stepNumber opened.setup.Value = 1 then
             skipInClient opened
         else
             opened)
        |> send (choose ProviderPresets.anthropic)
        |> send Msg.Advance
        |> send (edit Field.Key "fixture")
        |> send Msg.Advance

    let writing, effects = apply (ClientEvent.Setup Msg.Advance) editing

    let keyId =
        effects
        |> List.pick (function
            | ClientEffect.Setup(Effect.WriteKey(id, _, _)) -> Some id
            | _ -> None)

    let pending, effects =
        apply (ClientEvent.Setup(Msg.KeyWritten(keyId, Ok "/private/anthropic.key"))) writing

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Setup(Effect.Save(id, _, _, _)) -> Some id
            | _ -> None)

    apply (ClientEvent.Setup(Msg.Saved(id, Ok SettingsFixtures.defaults, None))) pending

let private fixtureServices baseline : Services =
    {
        settings = fun _ -> Task.FromResult(Ok baseline)
        writeKey = fun _ _ -> failtest "Unexpected key write"
        chatGptStatus = fun _ -> failtest "Unexpected registration check"
        discardKey = fun _ -> failtest "Unexpected cleanup"
        chatGptLogin = fun _ _ _ _ _ -> failtest "Unexpected login"
        models = fun _ _ -> Task.FromResult(Ok [])
        companionPacks = fun () -> [], []
        install = fun _ _ _ -> failtest "Unexpected download"
        save = fun _ _ _ -> Task.FromResult(Ok SettingsFixtures.defaults)
        saveCompanion =
            fun _ options ->
                Task.FromResult(
                    Ok
                        { ClientPreferences.defaults with
                            companion = options
                        }
                )
        sandboxHint = fun () -> None
    }

let private waitFor (device: TestTerminalDevice) text (cancellation: CancellationToken) =
    task {
        let timer = Stopwatch.StartNew()

        while not (device.Contains text) do
            if timer.Elapsed >= TimeSpan.FromSeconds 5. then
                failtestf "Waiting for %O after %d terminal starts. Screen:\n%s" text device.Starts device.Text

            do! Task.Delay(15, cancellation)
    }

let private interactWith (device: TestTerminalDevice) attach services preferences journey =
    async {
        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 12.)

        let running =
            SetupWizardRunner.runWith attach device services None preferences stop.Token

        let exercise: Task = journey device stop.Token

        try
            let! first = Task.WhenAny(exercise, running :> Task) |> Async.AwaitTask

            if obj.ReferenceEquals(first, running) && not exercise.IsCompleted then
                let! result = running |> Async.AwaitTask
                let _ = result |> Result.defaultWith (fun error -> failtestf "%O" error)
                failtest "The wizard exited before the terminal journey finished."

            do! exercise |> Async.AwaitTask
            let! result = running.WaitAsync(stop.Token) |> Async.AwaitTask
            return result |> Result.defaultWith (fun error -> failtestf "%O" error)
        finally
            stop.Cancel()
    }

let private interact width height services preferences journey =
    interactWith (TestTerminalDevice(width, height)) (ignore, ignore) services preferences journey

let private waitFocus (terminal: TerminalInteractionTests.TestPresentation) token key =
    terminal.WaitForFrame(
        $"focus on {key}",
        (fun frame -> frame.FocusedNode |> Option.map _.MetricName |> Option.filter ((=) key)),
        token
    )

let private runOpenAiStep4Terminal models selected journey =
    let saved = ResizeArray<string * string option>()
    let baseline = initial

    let services =
        { fixtureServices baseline with
            models = fun _ _ -> Task.FromResult(Ok models)
            writeKey = fun _ _ -> Ok "/private/openai.key"
            save =
                fun _ sections _ ->
                    for section in sections do
                        match section with
                        | ConfigurationSection.Model(Some binding) -> saved.Add(binding.model, binding.reasoning_effort)
                        | _ -> ()

                    Task.FromResult(Ok baseline)
        }

    let device = TestTerminalDevice(100, 30)
    let terminal = TerminalInteractionTests.TestPresentation(device)

    async {
        let! _ =
            interactWith device terminal.Attachments services ClientPreferences.defaults (fun device token ->
                task {
                    do! terminal.WaitFor("Download 8 companions", token)
                    device.Push "\t\r"
                    do! terminal.WaitFor("❯ Anthropic", token)
                    let openAiIndex = List.findIndex ((=) ProviderPresets.openAi) ProviderPresets.all
                    device.Push(String.replicate openAiIndex "\u001b[B")
                    do! terminal.WaitFor("❯ OpenAI", token)
                    device.Push "\r"
                    do! terminal.WaitFor("Paste API key", token)
                    device.Push "fixture\r"
                    do! terminal.WaitFor("❯ " + selected, token)
                    let! _ = waitFocus terminal token "setup:ModelId"
                    return! journey device terminal token
                })

        return List.ofSeq saved
    }


let private withFailingPreview brokenId exercise =
    task {
        use companion =
            new CompanionView(
                ignore,
                renderFrame =
                    (fun request ->
                        if request.Pack.Id = brokenId then
                            raise (IOException "missing preview asset")

                        use tileRenderer = new CompanionRenderer()
                        tileRenderer.Render request)
            )

        let director = AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)
        let snapshot = ClientState.create "" "setup"
        return! exercise companion (prepareWizardFrame director) snapshot
    }

let private pmxOptions =
    {
        Model = "/fixture/avatar.pmx"
        Display = AvatarDisplay.Auto
        Color = StageColor.Color
    }

let private palette = TerminalTheme.createForBackground None

let private drawWithPalette palette width height focus element =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    let tree = UiLayout.arrange UiViewState.Empty focus element bounds bounds
    let buffer = CellBuffer(width, height)

    let focused = Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)
    UiLayout.path focus tree |> Option.iter (List.iter (focused.Add >> ignore))

    UiDraw.draw
        (TerminalTheme.theme palette)
        (UiPrepare.update UiViewState.Empty tree)
        focus
        focused
        ValueNone
        Style.Default
        buffer
        tree
    |> ignore

    buffer, tree

let private draw = drawWithPalette palette

let private setupCardBounds tree =
    tree
    |> UiLayout.tryFind (fun node ->
        match node.Element.Node with
        | Bordered(spec, _) -> spec.Title = "◇ Galatea"
        | _ -> false)
    |> Option.map _.Bounds
    |> Option.defaultWith (fun () -> failtest "Expected the setup card")

let private modelCardBounds tree =
    setupCardBounds tree, (ClientPanelScreenTestFixture.find "setup:ModelId" tree).Bounds

let private companionStep () =
    let start = startScenario true ClientPreferences.defaults (Some initial) |> fst
    step (Msg.PacksDiscovered(start.packScan.Value, [], [])) start

let private pickCompanion (pack: CompanionPack) snapshot message =
    let packs =
        CompanionReleaseCatalog.all
        |> List.map (fun spec ->
            { pack with
                Id = spec.Id
                ModelMatch = spec.ModelMatch
            })

    let start = startScenario true ClientPreferences.defaults (Some snapshot) |> fst
    let wall = step (Msg.PacksDiscovered(start.packScan.Value, packs, [])) start

    match advanceWizard message wall with
    | pending, [ Effect.SaveCompanion(id, _, options) ], _ ->
        step
            (Msg.CompanionSaved(
                id,
                Ok
                    { start.preferences with
                        companion = options
                    }
            ))
            pending
    | _ -> failtest "expected a saved character selection"

let private pickCharacter pack snapshot index =
    pickCompanion pack snapshot (Msg.PickTile index)

let private previewId wizard =
    previewScenario wizard |> Option.map (fun (_, pack) -> pack.Id)

let private highlight choice wizard =
    let next, work, outcome = advanceWizard (Msg.SelectProvider choice) wizard
    Expect.isEmpty work "highlighting a provider performs no I/O"
    Expect.equal outcome Continue "highlighting only changes the preview"
    Expect.equal next.preferences wizard.preferences "browsing preserves preferences"
    next

let private wizardScreen width height wizard =
    let frame =
        renderScenario palette ignore wizard width height SetupWizardView.Compact None

    let buffer, _ = draw width height (focusScenario wizard) frame
    Array.init height buffer.RowText |> String.concat "\n"

let private unitTests =
    [
        testCase "Step 1 opens the installed roster before discovery and reconciles the disk catalog"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()
            let empty, _ = startScenario true ClientPreferences.defaults (Some initial)

            let packs =
                CompanionReleaseCatalog.all
                |> List.map (fun release -> { pack with Id = release.Id })

            let data = { empty.data with packs = packs }
            let model, effects = SetupWizard.start true data
            let wizard = { model = model; data = data }

            Expect.contains effects (Effect.DiscoverPacks model.packScan.Value) "discovery still runs"

            let roster = wizardScreen 120 36 wizard
            Expect.stringContains roster "Ollama · OpenRouter · any API" "the roster is available immediately"

            let focused = step (Msg.FocusTile 0) wizard
            let discovered = Msg.PacksDiscovered(model.packScan.Value, [ pack ], [])
            let refreshed = step discovered focused
            let removed = step (Msg.PacksDiscovered(model.packScan.Value, [], [])) focused

            match wizard.step, refreshed.step, removed.step with
            | Companion({ activity = Idle } as form),
              Companion { activity = Idle; focus = 0 },
              Companion { activity = OfferDownload } ->
                Expect.hasLength
                    (SetupRosterView.gallerySlots data palette model form 120 36)
                    8
                    "all installed tiles can render during discovery"

                Expect.isNone
                    (focusTransition (Some discovered) (Some focused) refreshed)
                    "refresh leaves keyboard focus alone"

                Expect.isNone removed.packScan "the completed scan clears its token"
                Expect.isEmpty removed.packs "vanished packs are removed"
            | _ -> failtest "Expected the installed roster, preserved focus, and a download offer after removal"

        testCase "Step 1 offers catalog downloads with only a custom companion installed"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()

            let custom =
                { fixture.Load() with
                    Id = "custom-companion"
                }

            let empty, _ = startScenario true ClientPreferences.defaults (Some initial)
            let data = { empty.data with packs = [ custom ] }
            let model, _ = SetupWizard.start true data
            let wizard = { model = model; data = data }

            let assertOffer stage (wizard: WizardScenario) =
                match wizard.step with
                | Companion { activity = OfferDownload } -> ()
                | _ -> failtestf "Expected download offer after %s" stage

            assertOffer "start" wizard
            assertOffer "Back" (wizard |> skipCharacter |> step Msg.Back)
            let discovered = Msg.PacksDiscovered(model.packScan.Value, [ custom ], [])
            let offer = step (Msg.PacksDiscovered(empty.packScan.Value, [ custom ], [])) empty
            assertOffer "PacksDiscovered" (step discovered wizard)
            assertOffer "custom pack discovered from an empty scan" offer

            Expect.stringContains (wizardScreen 100 30 offer) "Skip · Text only" "download card"
            let provider = skipCharacter offer
            Expect.equal provider.preferences.companion.Mode CompanionMode.Off "saved text only"
            Expect.equal (stepIndex provider) 2 "advanced after saving"
            Expect.isNone (previewId provider) "no custom-pack preview"

            let release =
                { custom with
                    Id = CompanionReleaseCatalog.all.Head.Id
                }

            let installedData = { data with packs = [ release ] }
            let installed, _ = SetupWizard.start true installedData

            let removed =
                step
                    (Msg.PacksDiscovered(installed.packScan.Value, [ custom ], []))
                    {
                        model = installed
                        data = installedData
                    }

            assertOffer "discovery removes the last catalog companion" removed

        testCase "Companion save and cancellation remove inactive roster controls"
        <| fun () ->
            let offer = companionStep ()
            let saving = offer |> step Msg.SkipCharacter |> wizardScreen 100 30
            Expect.stringContains saving "Saving companion preferences…" "waiting for the local write"

            for control in [ "Display"; "Text only"; "Enter select" ] do
                Expect.isFalse (saving.Contains control) "controls are absent during the write"

            let cancelling =
                offer |> step Msg.Download |> step Msg.Escape |> wizardScreen 120 36

            Expect.stringContains cancelling "Cancelling download…" "workers are stopping"

            for control in [ "[Cancel download]"; "waiting…" ] do
                Expect.isFalse (cancelling.Contains control) "no cancel action or discarded queue entries"

        testCase "Settings failure survives the companion step and retry exposes only live keys"
        <| fun () ->
            let start = startScenario true ClientPreferences.defaults None |> fst

            let failed =
                start
                |> step (Msg.SettingsLoaded(start.loading.Value, Error "Host read failed."))

            let scan = wizardScreen 80 24 failed
            Expect.stringContains scan "Host read failed." "scan keeps concurrent errors visible"
            Expect.stringContains scan "Esc skip · Ctrl+C exit" "exit instructions during scan"
            let provider = skipCharacter failed
            let screen = wizardScreen 100 30 provider
            Expect.stringContains screen "Host read failed." "the provider step retains the reason"
            Expect.stringContains screen "[Retry]" "settings can be retried"
            let loading = provider |> step Msg.Advance |> wizardScreen 100 30
            Expect.stringContains loading "Loading settings…" "retry in progress"
            Expect.stringContains loading "Esc back · Ctrl+C exit" "only navigation is available"

            for invalid in [ "Host read failed."; "Choose a provider."; "Enter continue" ] do
                Expect.isFalse (loading.Contains invalid) "stale error and provider controls are absent"

        testCase "Narrow companion list includes the focused pack failure"
        <| fun () ->
            let wizard = companionStep ()

            match wizard.step with
            | Companion form ->
                let spec = tiles[0].Value

                let failed =
                    wizard
                    |> updateWizard (fun model ->
                        { model with
                            step =
                                Companion
                                    { form with
                                        activity = Idle
                                        focus = 0
                                        failures = Map.ofList [ spec.Id, "Bad pack digest." ]
                                    }
                        })

                Expect.stringContains
                    (wizardScreen 54 20 failed)
                    "Bad pack digest."
                    "retry reason fits the compact roster"
            | _ -> failtest "Expected the companion roster"

        testCase "Preset and existing credentials stay exclusive and existing key bytes have no editor"
        <| fun () ->
            let existing =
                SettingsFixtures.changeProvider
                    SettingsFixtures.defaults.config.providers.Value["openai"]
                    None
                    None
                    (Some None)
                    (Some(Some "/private/openai.key"))
                    None

            let snapshot =
                { initial with
                    config =
                        { initial.config with
                            providers = Some(Map.ofList [ "openai", existing ])
                        }
                    provider_readiness =
                        Map.ofList
                            [
                                "openai",
                                {
                                    credential_present = true
                                    status = "Ready"
                                }
                            ]
                }

            let wizard = enter snapshot

            Expect.equal
                (providerChoices wizard.baseline |> List.head)
                (ProviderChoice.Existing "openai")
                "reusable provider first"

            Expect.equal
                (providerChoices wizard.baseline |> List.tail)
                (List.map ProviderChoice.Preset ProviderPresets.all)
                "all presets follow the saved provider"

            match (step Msg.Advance wizard).step with
            | Credential(ApiKey(_, File(path, true))) -> Expect.equal path "/private/openai.key" "only the reference"
            | _ -> failtest "Expected ready existing key reference"

            let next = wizard |> step (choose ProviderPresets.openAi)

            match next.step with
            | Provider form -> Expect.equal form.name.Text "openai-2" "suggest an unused provider name"
            | _ -> failtest "Expected a provider form"

            match (step Msg.Advance next).step with
            | Credential(ApiKey(_, Paste value)) ->
                Expect.equal value.Text "" "even a present standard variable opens paste"
            | _ -> failtest "Expected a new local key"

            let next = enter initial |> step Msg.Advance

            match next.step with
            | Credential(ApiKey(_, Paste value)) -> Expect.equal value.Text "" "paste is the fresh default"
            | _ -> failtest "Expected an empty paste editor"

            for preset in
                ProviderPresets.all
                |> List.filter (fun preset -> preset.kind <> ProviderKind.ChatGpt) do
                let state = enter initial |> step (choose preset)

                let state =
                    if preset = ProviderPresets.compatible then
                        step (edit Field.Endpoint "https://proxy.test/v1") state
                    else
                        state

                let credential = step Msg.Advance state

                let frame =
                    renderScenario palette ignore credential 120 36 SetupWizardView.Compact None

                let buffer, tree = draw 120 36 (focusScenario credential) frame

                match (ClientPanelScreenTestFixture.find "setup:Key" tree).Element.Node with
                | Edit(spec, true) -> Expect.equal spec.Placeholder "Hidden input" "masked key input"
                | _ -> failtest "Expected the masked paste editor"

                let screen = Array.init 36 buffer.RowText |> String.concat "\n"

                for obsolete in
                    [
                        "Use environment"
                        "Change variable"
                        "/stop-host"
                        "[Use "
                        "[Keep existing key]"
                    ] do
                    Expect.isFalse (screen.Contains obsolete) "new credentials only offer paste"

            let missingEndpoint =
                enter initial |> step (choose ProviderPresets.compatible) |> step Msg.Advance

            Expect.stringContains missingEndpoint.error.Value "Base URL" "compatible preset requires an endpoint"
        testCase "Saved file and environment credentials can be kept or replaced"
        <| fun () ->
            let original = SettingsFixtures.defaults.config.providers.Value["openai"]

            for file, env, label, missing, replace in
                [
                    Some "/private/old.key", None, "Key file · private", "! unavailable", "Replace API key"
                    None, Some "TEAM_KEY", "Environment · TEAM_KEY", "! not set", "Replace with local key"
                ] do
                for ready in [ false; true ] do
                    let dto =
                        SettingsFixtures.changeProvider original None None (Some env) (Some file) None

                    let baseline =
                        { initial with
                            config =
                                { initial.config with
                                    providers = Some(Map.ofList [ "openai", dto ])
                                }
                            provider_readiness =
                                Map.ofList
                                    [
                                        "openai",
                                        {
                                            credential_present = ready
                                            status = ""
                                        }
                                    ]
                        }

                    let credential = enter baseline |> step Msg.Advance
                    let screen = wizardScreen 120 36 credential

                    Expect.stringContains
                        screen
                        (label + "   " + (if ready then "✓ ready" else missing))
                        "saved readiness"

                    Expect.stringContains
                        screen
                        (if ready then "[Continue]" else "[Continue anyway]")
                        "readiness changes the advance action"

                    let summary = credential |> step Msg.Advance |> wizardScreen 120 36

                    Expect.equal
                        (summary.Contains("(" + missing + ")"))
                        (not ready)
                        "the model summary retains the credential warning"

                    let activate id caption state =
                        let mutable next = state

                        let frame =
                            renderScenario
                                palette
                                (fun msg -> next <- step msg next)
                                state
                                120
                                36
                                SetupWizardView.Compact
                                None

                        let _, tree = draw 120 36 (focusScenario state) frame

                        match (ClientPanelScreenTestFixture.find id tree).Element.Node with
                        | Button button ->
                            Expect.equal button.Label caption "action for this credential"
                            button.Activate()
                            next
                        | _ -> failtest "Expected a credential button"

                    let pasted =
                        activate "setup:paste" replace credential |> step (edit Field.Key "replacement")

                    let kept = activate "setup:keep-key" "Keep existing key" pasted
                    Expect.equal kept.step credential.step "restores the saved reference and readiness"

                    for state, expectedEnv, expectedFile in
                        [ kept, env, file; pasted, None, Some "/private/openai.key" ] do
                        let _, _, (_, sections) = state |> step Msg.Advance |> save

                        match sections with
                        | ConfigurationSection.Providers(Some providers) :: _ ->
                            Expect.equal
                                (providers["openai"].key_env, providers["openai"].key_file)
                                (expectedEnv, expectedFile)
                                "saved reference"
                        | _ -> failtest "Expected a provider update"

        testCase "Conflict keeps model and credential edits and retries against the refreshed version"
        <| fun () ->
            let editing =
                enter initial
                |> step Msg.Advance
                |> step (edit Field.Key "fixture-secret")
                |> step Msg.Advance
                |> step (edit Field.ModelId "custom-model")

            let writing, keyId =
                match advanceWizard Msg.Advance editing with
                | next, [ Effect.WriteKey(id, "anthropic", "fixture-secret") ], Continue -> next, id
                | _ -> failtest "The credential uses a local-only effect"

            let pending, id =
                match advanceWizard (Msg.KeyWritten(keyId, Ok "/private/anthropic.key")) writing with
                | next, [ Effect.Save(id, _, sections, _) ], Continue ->
                    Expect.isFalse
                        ((ClientProtocol.encode (Request.Settings("test", SettingsRequest.Update("version", sections))))
                            .Contains
                            "fixture-secret")
                        "wire settings contain only the reference"

                    match next.step with
                    | Model {
                                credential = ApiKey(_, File("/private/anthropic.key", true))
                            } -> ()
                    | _ -> failtest "The private draft is released before sending settings"

                    next, id
                | _ -> failtest "Config update follows the key write"

            let latest = { initial with version = "current" }

            let refused =
                step (Msg.Saved(id, Error(SaveFailure.Conflict(Ok latest)), None)) pending

            Expect.equal refused.baseline (Some latest) "refreshed configuration"
            Expect.equal (stepIndex refused) 3 "request a new key after discarding the pending file"
            Expect.stringContains refused.error.Value "Paste the API key again" "clear recovery action"

            let retried = refused |> step (edit Field.Key "replacement") |> step Msg.Advance

            match retried.step with
            | Model form ->
                Expect.equal
                    (resolvedModelOf retried form, form.query.Text)
                    ("custom-model", "custom-model")
                    "re-entering a key preserves the edited model"
            | _ -> failtest "Expected the model draft after re-entering the key"

            let path = "/private/anthropic.key"

            let provider =
                SettingsFixtures.changeProvider
                    SettingsFixtures.defaults.config.providers.Value["openai"]
                    None
                    None
                    (Some None)
                    (Some(Some path))
                    None

            let referenced =
                { latest with
                    config =
                        { latest.config with
                            providers = Some(Map.ofList [ "other", provider ])
                        }
                }

            Expect.isFalse
                (discardPendingKey path (SaveFailure.Conflict(Ok referenced)))
                "another provider still uses this key"

            Expect.isTrue
                (discardPendingKey path (SaveFailure.Refused "invalid model"))
                "validation refusal discards the private file"

            let original = SettingsFixtures.defaults

            let pending, id, _ =
                enter original
                |> step Msg.Advance
                |> step Msg.Advance
                |> step (edit Field.ModelId "custom-model")
                |> save

            let latest = { original with version = "current" }

            let refused =
                step (Msg.Saved(id, Error(SaveFailure.Conflict(Ok latest)), None)) pending

            let _, _, (version, sections) = save refused
            Expect.equal version "current" "refreshed version"

            match sections with
            | [ ConfigurationSection.Providers(Some providers); ConfigurationSection.Model(Some model) ] ->
                Expect.equal model.model "custom-model" "manual ID survives"
                Expect.equal providers["openai"].key_env (Some "OPENAI_API_KEY") "environment reference survives"
            | _ -> failtest "Expected one update of both settings sections"
        testCase "conflicting provider edits and deletion require a fresh provider and credential selection"
        <| fun () ->
            let original = SettingsFixtures.defaults
            let provider = original.config.providers.Value["openai"]
            let pending, id, _ = save (enter original |> step Msg.Advance |> step Msg.Advance)

            for replacement in
                [
                    Some(
                        SettingsFixtures.changeProvider
                            provider
                            None
                            (Some(Some "https://changed.invalid/v1"))
                            None
                            None
                            None
                    )
                    Some(SettingsFixtures.changeProvider provider None None (Some(Some "OTHER_KEY")) (Some None) None)
                    Some(
                        SettingsFixtures.changeProvider
                            provider
                            None
                            None
                            (Some None)
                            (Some(Some "/keys/other.key"))
                            None
                    )
                    Some(ProviderDto.ChatGpt(Some "/other/auth"))
                    None
                ] do
                let latest =
                    { original with
                        version = "changed"
                        config =
                            { original.config with
                                providers = replacement |> Option.map (fun dto -> Map.ofList [ "openai", dto ])
                            }
                    }

                let reviewed =
                    step (Msg.Saved(id, Error(SaveFailure.Conflict(Ok latest)), None)) pending

                Expect.equal (stepIndex reviewed) 2 "old credential cannot be retried"
                Expect.stringContains reviewed.error.Value "changed externally" "explains review"
                Expect.contains (providerChoices reviewed.baseline) reviewed.providers.choice "valid selection"
                let back = reviewed |> step Msg.Advance |> step Msg.Back
                Expect.equal (stepIndex back) 2 "back from fresh credential step"

                renderScenario (TerminalTheme.createForBackground None) ignore back 80 24 SetupWizardView.Compact None
                |> ignore

        testCase "stale async replies leave focus in the active editor"
        <| fun () ->
            let wizard =
                enter initial
                |> step (choose ProviderPresets.compatible)
                |> step Msg.ToggleAdvanced

            for message in
                [
                    Msg.RegistrationChecked(Guid.NewGuid(), registration LocalState.Ready)
                    Msg.LoginFinished(Guid.NewGuid(), registration LocalState.Ready, LoginOutcome.SignedIn false)
                    Msg.SettingsLoaded(Guid.NewGuid(), Ok initial)
                    Msg.DownloadFinished(Guid.NewGuid(), Error "old reply")
                ] do
                let next = step message wizard
                Expect.isNone (focusTransition (Some message) (Some wizard) next) "no programmatic focus request"

        testCase "recreating a registration only flags an account switch for a previously configured path"
        <| fun () ->
            let directory = "/galatea"
            let path = AgentDirectory.chatGptAuthPath directory

            let account: Providers.ChatGptOAuth.Registration =
                {
                    clientId = "client"
                    subject = "subject"
                    email = None
                    tokens = None
                }

            let changed = SetupCommand.accountChanged directory path
            Expect.isFalse (changed [] None account) "fresh signup"
            Expect.isFalse (changed [ Some "/different/auth" ] None account) "unrelated path"
            Expect.isTrue (changed [ Some path ] None account) "explicit path was pinned"
            Expect.isTrue (changed [ None ] None account) "default registration was pinned"
            Expect.isFalse (changed [ None ] (Some account) account) "same identity"
            Expect.isTrue (changed [] (Some { account with subject = "other" }) account) "account switch"
        testCase "ChatGPT routes all local states and cancels old model discovery on back"
        <| fun () ->
            for state in
                [
                    LocalState.Unregistered
                    LocalState.SignedOut
                    LocalState.Expired
                    LocalState.Invalid
                    LocalState.RefreshPending
                    LocalState.ConsentRequired
                    LocalState.Ready
                    LocalState.Refreshable
                ] do
                let chat = enter initial |> step (choose ProviderPresets.chatGpt)

                let pending, check =
                    match advanceWizard Msg.Advance chat with
                    | next, [ Effect.CheckRegistration(id, None) ], Continue -> next, id
                    | _ -> failtest "Expected local registration read"

                let credential = step (Msg.RegistrationChecked(check, registration state)) pending

                let model, discovery =
                    match advanceWizard Msg.Advance credential with
                    | next, [ Effect.DiscoverModels(id, HostRegistration None) ], Continue ->
                        Expect.isTrue (state = LocalState.Ready || state = LocalState.Refreshable) "ready without login"
                        next, id
                    | signing, [ Effect.Login(id, None, consent, _) ], Continue ->
                        Expect.equal
                            consent
                            (state = LocalState.ConsentRequired)
                            "only missing consent requests plan permission"

                        let cancelled =
                            step (Msg.LoginFinished(id, registration state, LoginOutcome.Failed "Cancelled")) signing

                        Expect.equal (stepIndex cancelled) 3 "cancelling remains on credential"
                        Expect.equal cancelled.error (Some "Cancelled") "updated login feedback"

                        match
                            advanceWizard
                                (Msg.LoginFinished(id, registration LocalState.Ready, LoginOutcome.SignedIn true))
                                signing
                        with
                        | next, [ Effect.DiscoverModels(id, HostRegistration None) ], Continue ->
                            Expect.isTrue next.restart "account replacement notice survives to save"
                            next, id
                        | _ -> failtest "Ready registration should advance after OAuth"
                    | _ -> failtest "Unexpected ChatGPT branch"

                Expect.stringContains (wizardScreen 100 36 chat) "○ 3 Sign-in" "OAuth provider breadcrumb"
                let screen = wizardScreen 100 36 model
                Expect.stringContains screen "✓ 3 Sign-in" "completed OAuth breadcrumb"

                let summary =
                    screen.Split('\n') |> Array.find (fun row -> row.Contains "◆ Provider")

                Expect.stringContains summary " · Sign-in ChatGPT registration" "OAuth credential summary"
                Expect.isFalse (summary.Contains "Key ") "OAuth summary omits the API-key label"

                for message, expected in [ Msg.Escape, Continue; Msg.Back, Continue; Msg.Cancel, Outcome.Cancel ] do
                    let _, effects, outcome = advanceWizard message model

                    Expect.equal
                        (effects, outcome)
                        ([ Effect.CancelModelDiscovery discovery ], expected)
                        "leaving retires discovery"

                let back = step Msg.Escape model

                let stale =
                    step
                        (Msg.ModelsLoaded(discovery, Ok [ SettingsFixtures.availableModel "stale" "Stale" None None ]))
                        back

                Expect.equal (stepIndex stale) 3 "late response cannot re-open the third step"

                match advanceWizard Msg.Advance stale with
                | _, [ Effect.DiscoverModels(current, _) ], _ ->
                    Expect.notEqual current discovery "re-entry fetches again"
                | _ -> failtest "Re-entry must clear model discovery"

            let path = "/registration/custom.json"

            let provider = ProviderDto.ChatGpt(Some path)

            let baseline =
                { initial with
                    config =
                        { initial.config with
                            providers = Some(Map.ofList [ "team", provider ])
                        }
                }

            for attached in [ false; true ] do
                let custom =
                    enter baseline
                    |> updateWizard (fun model -> { model with attached = attached })
                    |> step (Msg.SelectProvider(ProviderChoice.Existing "team"))

                match advanceWizard Msg.Advance custom with
                | pending, [ Effect.CheckRegistration(id, selected) ], _ ->
                    Expect.equal selected (Some path) "Step 3 checks the saved account"

                    let ready =
                        step (Msg.RegistrationChecked(id, registration LocalState.Ready)) pending

                    match advanceWizard Msg.Advance ready with
                    | model, [ Effect.DiscoverModels(_, source) ], _ ->
                        Expect.equal
                            source
                            (if attached then
                                 HostRegistration(Some "team")
                             else
                                 LocalRegistration(Some path))
                            "discover for the selected account"

                        let _, _, (_, sections) = save (model |> step (edit Field.ModelId "team-model"))

                        Expect.contains
                            sections
                            (ConfigurationSection.Providers baseline.config.providers)
                            "saving keeps the custom auth_file"
                    | _ -> failtest "Expected model discovery"
                | _ -> failtest "Expected saved registration check"
        testCase "provider detail saves before OAuth, returns to the selected account, and preserves Session defaults"
        <| fun () ->
            let path = "/private/second.json"

            let project =
                {
                    workdir = "/project"
                    context_window = None
                    provider = "openai"
                    model = "project-model"
                    reasoning_effort = None
                }

            let dto = ProviderDto.ChatGpt(Some path)

            let providers =
                SettingsFixtures.defaults.config.providers.Value
                |> Map.add "shared" dto
                |> Map.add "implicit" (ProviderDto.ChatGpt None)

            let baseline =
                { SettingsFixtures.defaults with
                    config =
                        { SettingsFixtures.defaults.config with
                            providers = Some providers
                        }
                }

            let session = ClientPanelTestFixture.initial ()

            let opening =
                { session with
                    conversationDefaults = Some baseline
                    projectDefaults = Some(project.workdir, Ok(Some project))
                }

            let config = act (ClientAction.OpenPanel PanelKind.Settings) opening

            let settings id value =
                ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(value)))

            let loaded =
                apply (settings (PanelRouter.activeRequest config config.panel.Value).Value baseline) config
                |> fst

            let detail target =
                act (ClientAction.Detail(DetailAction.Open target))

            let collection =
                loaded |> detail (SettingsDetail.Collection SettingsCollection.Providers)

            let edit field value =
                ClientPanelTestFixture.set (FormField.Detail(ConfigFieldId.Provider field)) value

            let form =
                collection
                |> detail (SettingsDetail.AddProvider ProviderPresets.chatGpt)
                |> edit ProviderField.AuthFile path

            let click state =
                ClientPanelTestFixture.invoke
                    "Enter"
                    (ClientPanelTestFixture.panelKey (PanelKeys.button PanelKind.SettingsDetail "detail:chatgpt") state)
                    state

            let screen state =
                ClientPanelTestFixture.frame 120 42 ignore state |> fst

            Expect.stringContains (screen form) "Save and sign in" "new form"
            Expect.stringContains (screen form) path "editable registration path"

            let collision = form |> edit ProviderField.Name "openai"
            let invalid, work = click collision
            Expect.isEmpty work "duplicate name fails local validation"
            Expect.isNone invalid.setup "OAuth never started"
            Expect.equal invalid.panel.Value.scope form.panel.Value.scope "form retained"

            let saving, work = click form
            Expect.isNone saving.setup "await accepted snapshot"

            let id, saved =
                match work with
                | [ ClientEffect.Send(Request.Settings(id,
                                                       SettingsRequest.Update(version,
                                                                              [ ConfigurationSection.Providers(Some updated) ]))) ] ->
                    Expect.equal version baseline.version "optimistic save"
                    Expect.equal updated["chatgpt"] dto "custom registration persisted"

                    id,
                    { baseline with
                        version = "accepted"
                        config =
                            { baseline.config with
                                providers = Some updated
                            }
                    }
                | other -> failtestf "Expected only a provider update, got %O" other

            let refused, _ =
                apply
                    (ClientEvent.Received(
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Refused
                                text = "Configuration changed; reopen to retry."
                            }
                    ))
                    saving

            Expect.isNone refused.setup "conflict cannot start OAuth"
            Expect.equal refused.panel.Value.scope form.panel.Value.scope "preserve draft"
            Expect.stringContains (screen refused) path "field survives the refusal"
            let managing, effects = apply (settings id saved) saving

            Expect.isFalse
                (effects
                 |> List.exists (function
                     | ClientEffect.Setup(Effect.DiscoverPacks _) -> true
                     | _ -> false))
                "credential management opens without scanning companion packs"

            let checking =
                match managing.setup.Value.step with
                | Credential(ChatGpt(provider, Checking id)) ->
                    Expect.equal
                        (provider.name, provider.path, provider.existing)
                        ("chatgpt", Some path, true)
                        "accepted account"

                    id
                | other -> failtestf "Expected registration check, got %O" other

            let managing =
                { managing with
                    availableModels =
                        [
                            for name in [ "chatgpt"; "shared"; "openai" ] ->
                                Some name,
                                {
                                    definition = Some saved.config.providers.Value[name]
                                    state = AvailableModelState.Ready []
                                }
                        ]
                        |> Map.ofList
                }

            let signedOut =
                send (Msg.RegistrationChecked(checking, registration LocalState.SignedOut)) managing

            let pending, login = apply (ClientEvent.Setup Msg.Login) signedOut

            let operation =
                match login with
                | [ ClientEffect.Setup(Effect.Login(id, actual, false, paths)) ] ->
                    Expect.equal actual (Some path) "separate account"
                    Expect.equal (List.sort paths) [ None; Some path; Some path ] "every saved ChatGPT registration"
                    id
                | other -> failtestf "Expected login, got %O" other

            let verifyClosed ready (closed: ClientSnapshot, effects) =
                Expect.isNone closed.setup "OAuth finished"

                Expect.equal
                    (closed.availableModels
                     |> Map.keys
                     |> Seq.choose (fun name -> name)
                     |> Seq.toList)
                    [ "openai" ]
                    "credentials invalidate shared discovery"

                Expect.equal closed.focusOrigin.region FocusRegion.Panel "return focus to Config"
                Expect.equal closed.panel.Value.scope collection.panel.Value.scope "Providers restored"

                Expect.equal
                    (ClientConfigTestFixture.detailSelection closed.panel.Value)
                    (Some "provider:chatgpt")
                    "account selected"

                let read =
                    match effects with
                    | [ ClientEffect.Send(Request.Settings(id, SettingsRequest.Get(Some workdir))) ] when
                        workdir = ((ClientState.conversation closed).Workdir(closed.sessions))
                        ->
                        id
                    | other -> failtestf "Expected only a readiness refresh, got %O" other

                let status =
                    {
                        credential_present = ready
                        status = if ready then "Ready" else "Signed out"
                    }

                let fresh =
                    { saved with
                        project = Some project
                        provider_readiness = saved.provider_readiness.Add("chatgpt", status)
                    }

                let finished = apply (settings read fresh) closed |> fst

                Expect.equal
                    finished.conversationDefaults
                    (Some { fresh with project = None })
                    "refresh provider readiness"

                Expect.equal
                    (ClientState.projectDefaults finished project.workdir)
                    (Some project)
                    "retain project defaults"

                Expect.equal
                    (ClientState.selectedSession finished).Value.binding
                    (ClientState.selectedSession opening).Value.binding
                    "Session untouched"

                finished

            let cancelling, cancel = apply (ClientEvent.Setup Msg.Escape) pending
            Expect.equal cancel [ ClientEffect.Setup(Effect.CancelLogin operation) ] "wait for worker cleanup"

            apply
                (ClientEvent.Setup(
                    Msg.LoginFinished(operation, registration LocalState.SignedOut, LoginOutcome.Cancelled)
                ))
                cancelling
            |> verifyClosed false
            |> ignore

            let raced =
                apply
                    (ClientEvent.Setup(
                        Msg.LoginFinished(operation, registration LocalState.Ready, LoginOutcome.SignedIn true)
                    ))
                    cancelling
                |> verifyClosed true

            Expect.stringContains
                (screen raced)
                "restart"
                "successful exchange racing cancellation retains restart notice"

            let connected =
                send (Msg.LoginFinished(operation, registration LocalState.Ready, LoginOutcome.SignedIn false)) pending

            Expect.stringContains
                (wizardScreen 100 30 (scenario connected))
                "Choose model…"
                "ready credentials can choose a model"

            let finished = apply (ClientEvent.Setup Msg.Advance) connected |> verifyClosed true
            let existing = finished |> detail (SettingsDetail.Provider(Some "chatgpt"))
            Expect.stringContains (screen existing) "Manage ChatGPT sign-in" "saved ready provider"
            let verifying, verify = click existing

            let verifyId =
                match verify with
                | [ ClientEffect.Send(Request.Settings(id, SettingsRequest.Get(Some workdir))) ] when
                    workdir = ((ClientState.conversation existing).Workdir(existing.sessions))
                    ->
                    id
                | other -> failtestf "Expected an active-workdir settings read, got %O" other

            let again, _ =
                apply (settings verifyId finished.conversationDefaults.Value) verifying

            match again.setup.Value.step with
            | Credential(ChatGpt(_, Checking id)) ->
                let ready =
                    send (Msg.RegistrationChecked(id, registration LocalState.Refreshable)) again

                let picker, effects = apply (ClientEvent.Setup Msg.ChooseChatGptModel) ready

                match picker.panel.Value.state with
                | PanelPage.ModelPicker model ->
                    Expect.equal model.selected (Some(ModelSelection.Custom(Some "chatgpt"))) "picker targets ChatGPT"
                | _ -> failtest "Expected model picker"

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.Send(Request.Settings(_, SettingsRequest.AvailableModels(Some provider))) when
                             provider.value = "chatgpt"
                             ->
                             true
                         | _ -> false))
                    "fresh discovery"
            | _ -> failtest "Expected direct credential management"

        testCase "A successful model save binds the draft or current Session and skips a configured PMX"
        <| fun () ->
            let initial = ClientState.create "/project" "draft" |> chatSettings

            let draft, effects =
                modelSaved
                    { initial with
                        projectDefaults = Some(initial.workdir, Ok None)
                    }

            let sends =
                List.choose (function
                    | ClientEffect.Send request -> Some request
                    | _ -> None)

            Expect.isEmpty (sends effects) "saving setup does not re-read a confirmed empty project"

            Expect.equal
                (ClientState.projectResolution draft initial.workdir)
                (Some(Ok None))
                "the project is still absent"

            let _, effects =
                apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status)) draft

            match sends effects with
            | [ Request.HostStatus _ ] -> ()
            | other -> failtestf "Expected only a host.status request, got %O" other

            let current = ClientState.conversation draft
            let provider, model, effort = ClientState.conversationBinding draft current
            Expect.equal provider (Some "anthropic") "new provider bound to draft"
            Expect.equal model ProviderPresets.anthropic.model "new model bound to draft"
            Expect.equal effort (Some "medium") "Claude effort bound to draft"
            Expect.isNone draft.setup "successful save opens the workspace immediately"

            let withSession =
                { initial with
                    conversations = initial.conversations.Add("draft", ConversationState.bind "session" current)
                    preferences =
                        { initial.preferences with
                            avatar = Some pmxOptions
                        }
                }

            let completed, effects =
                withSession
                |> PanelRouter.openPanel (PanelPage.Settings SettingsModel.Empty)
                |> modelSaved

            Expect.isNone completed.panel "saving returns to the workspace"
            Expect.isEmpty completed.coveredPanels "the covered Settings panel also closes"
            Expect.isSome completed.director.setupCompletedAt "completion reaction can start"
            Expect.equal completed.focusOrigin.region FocusRegion.Composer "workspace composer is focused"

            let id =
                effects
                |> List.pick (function
                    | ClientEffect.Send(Request.Control(id, ControlRequest.Bind("session", binding))) ->
                        Expect.equal binding.model ProviderPresets.anthropic.model "bound model"
                        Expect.equal binding.reasoning_effort (Galatea.Protocol.Change.Set "medium") "bound effort"
                        Some id
                    | _ -> None)

            let refused, _ =
                apply
                    (ClientEvent.Received(
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Unavailable
                                text = "Session busy."
                            }
                    ))
                    completed

            Expect.equal refused.conversationDefaults (Some SettingsFixtures.defaults) "model config remains saved"
            Expect.stringContains refused.notice.Value "Model saved" "partial success remains explicit"
        testCase "Verified releases populate the ring one by one and a cancelled run keeps completed packs"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()
            let mutable wizard = companionStep () |> step Msg.Download

            for index, spec in List.indexed CompanionReleaseCatalog.all do
                match wizard.step with
                | Companion { activity = Downloading job } ->
                    Expect.equal job.active.Count (min 4 (8 - index)) "fill all available slots"
                    Expect.equal wizard.packs.Length index "each completion is visible immediately"
                    let id = job.active |> Map.findKey (fun _ release -> release.Id = spec.Id)
                    let cancelling, commands, _ = advanceWizard Msg.Escape wizard

                    Expect.equal
                        commands
                        [ for KeyValue(key, _) in job.active -> Effect.CancelDownload key ]
                        "cancel all active slots"

                    Expect.equal
                        (advanceWizard Msg.Cancel wizard)
                        (cancelling, commands, Continue)
                        "Ctrl+C cancels the same transfers"

                    Expect.equal
                        (advanceWizard Msg.Cancel cancelling)
                        (cancelling, [], Continue)
                        "wait for cancellation"

                    let mutable cancelled = cancelling

                    for KeyValue(key, _) in job.active do
                        let next, work, _ =
                            advanceWizard (Msg.DownloadFinished(key, Error "Cancelled.")) cancelled

                        Expect.isEmpty work "cancellation never admits queued packs"
                        cancelled <- next

                    Expect.equal cancelled.packs wizard.packs "completed packs survive"

                    Expect.equal
                        (focusScenario cancelled)
                        "setup:tile-4"
                        "interactive wall even when cancelled before first publish"

                    wizard <- step (Msg.DownloadFinished(id, Ok { pack with Id = spec.Id })) wizard
                | _ -> failtest "Expected the next transfers"

            Expect.equal wizard.packs.Length 8 "all eight installed"

            for i, release in List.indexed tiles do
                let selected, effects, _ = advanceWizard (Msg.PickTile i) wizard

                let id, options =
                    match effects with
                    | [ Effect.SaveCompanion(id, _, options) ] -> id, options
                    | _ -> failtest "Expected preference save"

                let prefs =
                    { ClientPreferences.defaults with
                        companion = options
                    }

                let next = step (Msg.CompanionSaved(id, Ok prefs)) selected
                let id = release |> Option.map _.Id

                let expected =
                    match id with
                    | Some "claude" -> ProviderPresets.anthropic
                    | Some "deepseek" -> ProviderPresets.deepSeek
                    | Some "gpt" -> ProviderPresets.chatGpt
                    | Some id -> (ProviderPresets.forCharacter id).Value
                    | None -> ProviderPresets.compatible

                Expect.equal next.providers.choice (ProviderChoice.Preset expected) "matching provider suggestion"
                Expect.equal (stepIndex next) 2 "advances to providers"
                Expect.equal (stepIndex (step Msg.Back next)) 1 "back returns to roster"

            match advanceWizard (Msg.SelectCompanion CompanionMode.Off) wizard with
            | saving, [ Effect.SaveCompanion(id, _, options) ], _ ->
                Expect.equal options.Mode CompanionMode.Off "off is persisted"
                let failed = step (Msg.CompanionSaved(id, Error "Permission denied.")) saving
                Expect.equal (stepIndex failed) 2 "failed preferences do not block model setup"
                Expect.stringContains failed.error.Value "Permission denied" "failure visible"
            | _ -> failtest "Expected preference save"

            let pmx, _ =
                startScenario
                    false
                    { ClientPreferences.defaults with
                        avatar = Some pmxOptions
                    }
                    None

            Expect.equal (stepIndex pmx) 2 "PMX bypasses the character step immediately"

        testCase "Out-of-order publications render dark silhouettes beside live, failed and waiting packs"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pending, work, _ = advanceWizard Msg.Download (companionStep ())

            let slot name =
                work
                |> List.pick (function
                    | Effect.Download(id, spec) when spec.Id = name -> Some(id, spec)
                    | _ -> None)

            let claude, failedSpec = slot "claude"
            let glm, _ = slot "glm"
            let gemini, spec = slot "gemini"

            let partial =
                pending
                |> step (
                    Msg.DownloadProgress(
                        claude,
                        {
                            DownloadedBytes = failedSpec.Bytes
                            TotalBytes = None
                        }
                    )
                )
                |> step (Msg.DownloadFinished(claude, Error "offline"))
                |> step (Msg.DownloadFinished(glm, Ok { fixture.Load() with Id = "glm" }))
                |> step (
                    Msg.DownloadProgress(
                        gemini,
                        {
                            DownloadedBytes = spec.Bytes / 2L
                            TotalBytes = None
                        }
                    )
                )

            match partial.step with
            | Companion { activity = Downloading job } ->
                Expect.isFalse (job.progress.ContainsKey failedSpec.Id) "discard bytes from the failed download"
                Expect.equal job.progress[spec.Id].DownloadedBytes (spec.Bytes / 2L) "retain the active download"
            | _ -> failtest "Expected parallel downloads to continue"

            let drawn = ResizeArray<_>()

            let tile _ _ (pack: CompanionPack) silhouette =
                drawn.Add(pack.Id, silhouette)
                None

            let frame =
                renderScenarioGallery tile palette ignore partial 120 36 SetupWizardView.Compact None

            let buffer, _ = draw 120 36 (focusScenario partial) frame
            let screen = Array.init 36 buffer.RowText |> String.concat "\n"
            Expect.sequenceEqual drawn [ "glm", true ] "newly installed pack requests a silhouette immediately"

            for text in [ "Waking 1 / 8"; "! retry"; "↓ 50%"; "waiting…"; "✓"; "Claude · offline" ] do
                Expect.stringContains screen text "wall reflects each pack independently"

        testCase "Download-time hover reveals only the installed tile under the pointer"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()
            let downloading, work, _ = advanceWizard Msg.Download (companionStep ())

            let finish name =
                work
                |> List.pick (function
                    | Effect.Download(id, spec) when spec.Id = name ->
                        Some(Msg.DownloadFinished(id, Ok { pack with Id = name }))
                    | _ -> None)

            let mutable wizard = step (finish "deepseek") downloading

            let render completed highlighted expectedArt =
                let art = ResizeArray<_>()

                let tileFrame _ _ (pack: CompanionPack) silhouette =
                    art.Add(pack.Id, silhouette)
                    None

                let dispatch message =
                    let next, effects, outcome = advanceWizard message wizard

                    Expect.isNone
                        (focusTransition (Some message) (Some wizard) next)
                        "hover leaves keyboard focus alone"

                    Expect.isEmpty effects "hover starts no work"
                    Expect.equal outcome Continue "hover stays in the wizard"
                    wizard <- next

                let view =
                    renderScenarioGallery tileFrame palette dispatch wizard 120 36 SetupWizardView.Compact None

                Expect.equal (focusScenario wizard) "setup:cancel-download" "cancel keeps keyboard focus"
                let buffer, tree = draw 120 36 (focusScenario wizard) view

                let node i =
                    ClientPanelScreenTestFixture.find $"setup:tile-%d{i}" tree

                let hub = (node 4).Bounds

                let hubText =
                    [
                        for y in hub.Y .. hub.Bottom - 1 do
                            for x in hub.X .. hub.Right - 1 -> buffer[x, y].Text
                    ]
                    |> String.concat ""

                Expect.stringContains hubText $"Waking %d{completed} / 8" "center shows aggregate progress"
                Expect.isFalse (hubText.Contains "Esc to cancel") "the download action belongs to the footer"
                Expect.sequenceEqual art expectedArt "only installed tiles request art in the indicated colors"

                for i in 0..8 do
                    let bounds = (node i).Bounds

                    let expected =
                        if Some i = highlighted then
                            palette.Accent
                        else
                            palette.Hairline

                    Expect.equal buffer[bounds.X, bounds.Y].Style.Foreground expected $"tile %d{i} border"

                tree

            let hover i tree =
                let tile = ClientPanelScreenTestFixture.find $"setup:tile-%d{i}" tree
                let bindings = ClientPanelScreenTestFixture.configured tile
                Expect.isNone bindings.Click "download tiles have no click action"
                bindings.HoverEnter.Value()

            render 1 None [ "deepseek", true ] |> hover 1
            let revealed = render 1 (Some 1) [ "deepseek", false ]
            let unchanged, effects, outcome = advanceWizard (Msg.PickTile 1) wizard

            Expect.isTrue
                (obj.ReferenceEquals(unchanged, wizard))
                "picking the installed tile leaves the download alone"

            Expect.isEmpty effects "picking cannot select or cancel"
            Expect.equal outcome Continue "picking cannot advance"
            let cancel = ClientPanelScreenTestFixture.find "setup:cancel-download" revealed
            (ClientPanelScreenTestFixture.configured cancel).HoverEnter.Value()
            render 1 None [ "deepseek", true ] |> hover 2
            render 1 None [ "deepseek", true ] |> ignore
            wizard <- step (finish "gemini") wizard
            render 2 (Some 2) [ "deepseek", true; "gemini", false ] |> hover 4
            render 2 None [ "deepseek", true; "gemini", true ] |> ignore

        testCase "Catalogs list named choices in case-insensitive alphabetical order"
        <| fun () ->
            let alphabetical names =
                List.sortWith (fun a b -> StringComparer.OrdinalIgnoreCase.Compare(a, b)) names

            let companions = CompanionReleaseCatalog.all |> List.map tileName
            Expect.equal companions (alphabetical companions) "companion tile names"

            let named, fallback = List.splitAt 9 ProviderPresets.all
            let labels = named |> List.map _.label
            Expect.equal labels (alphabetical labels) "named provider labels"
            Expect.equal fallback [ ProviderPresets.compatible ] "generic preset comes last"

        testCase "Skipping the companion exposes all ten starter rows with ready-to-use official defaults"
        <| fun () ->
            let official =
                [
                    ProviderPresets.deepSeek
                    ProviderPresets.gemini
                    ProviderPresets.qwen
                    ProviderPresets.kimi
                    ProviderPresets.glm
                    ProviderPresets.grok
                ]

            let start = enter initial
            let mutable wizard = start
            let dispatch message = wizard <- step message wizard

            let frame =
                renderScenario palette dispatch start 120 36 SetupWizardView.Compact None

            let _, tree = draw 120 36 (focusScenario start) frame

            match (ClientPanelScreenTestFixture.find "setup:providers" tree).Element.Node with
            | ListBox list ->
                let labels =
                    list.Items |> Seq.map (fun row -> row.Split("  ") |> Array.head) |> Seq.toList

                Expect.equal
                    labels
                    [
                        "STARTER PRESETS"
                        "Anthropic"
                        "ChatGPT"
                        "DeepSeek"
                        "Gemini"
                        "GLM"
                        "Grok"
                        "Kimi"
                        "OpenAI"
                        "Qwen"
                        "OpenAI-Compatible"
                    ]
                    "all starter rows appear in order without a companion"

                for preset in ProviderPresets.all do
                    let row = list.Items[List.findIndex ((=) preset.label) labels]

                    let badge =
                        if preset = ProviderPresets.chatGpt then "Sign-in"
                        elif preset = ProviderPresets.compatible then "custom URL"
                        else "API key"

                    Expect.equal (row.Substring(preset.label.Length).Trim()) badge "starter badge"

                for preset in official do
                    let index = List.findIndex ((=) preset.label) labels
                    list.OnFocus index
                    Expect.equal wizard.providers.name.Text preset.name "selecting the row sets the provider name"
                    Expect.equal wizard.providers.endpoint.Text preset.baseUrl.Value "official endpoint is prefilled"

                    for width, height in [ 80, 24; 120, 36 ] do
                        let screen = wizardScreen width height wizard
                        Expect.stringContains screen ("❯ " + preset.label) "the selected row stays visible"
                        Expect.stringContains screen "╯" "the bottom of the card fits"
                        Expect.stringContains screen "Continue" "the action stays visible"

                    let collapsed = wizardScreen 120 36 wizard

                    Expect.stringContains collapsed "[Custom provider name]" "only the name is hidden"
                    Expect.stringContains collapsed "Base URL" "the endpoint is directly editable"
                    Expect.stringContains collapsed preset.baseUrl.Value "the editor shows the official endpoint"

                    let credential = step Msg.Advance wizard

                    match credential.step with
                    | Credential(ApiKey(_, Paste value)) -> Expect.equal value.Text "" "new credentials start empty"
                    | _ -> failtest "Expected a paste editor"

                    let modelStep = credential |> step (edit Field.Key "fixture") |> step Msg.Advance

                    match modelStep.step with
                    | Model form ->
                        Expect.equal
                            (Some(resolvedModelOf modelStep form), form.query.Text)
                            (preset.model, "")
                            "starter model selected with empty filter"
                    | _ -> failtest "Expected the model form"
            | _ -> failtest "Expected a starter preset list"

        testCase "Region labels normalize endpoint edits and use compact labels on a narrow card"
        <| fun () ->
            let preset = ProviderPresets.qwen
            let international = (ProviderPresets.internationalEndpoint preset).Value
            let wizard = enter initial |> step (choose preset)

            for endpoint, label, target in
                [
                    preset.baseUrl.Value, "CN", international
                    international, "Intl", preset.baseUrl.Value
                    "HTTPS://DASHSCOPE-INTL.ALIYUNCS.COM:443/compatible-mode/v1/", "Intl", preset.baseUrl.Value
                    international.ToUpperInvariant(), "Custom", international
                    "https://proxy.test", "Custom", international
                ] do
                let edited = step (edit Field.Endpoint ("  " + endpoint + "///  ")) wizard

                Expect.stringContains
                    (wizardScreen 40 30 edited)
                    ("[Region ‹" + label + "›]")
                    "compact region follows the field"

                Expect.equal
                    (ProviderPresets.savedCompatible "work" (Some edited.providers.endpoint.Text))
                    (if label = "Custom" then None else Some preset)
                    "saved provider recognition follows the same canonical endpoint"

                let switched =
                    edited
                    |> updateWizard (fun model ->
                        { model with
                            feedback = Some(Problem "previous notice")
                        })
                    |> step Msg.ToggleRegion

                Expect.equal switched.providers.endpoint.Text target "provider draft follows normalized endpoint"
                Expect.isNone switched.feedback "successful toggle clears the notice"

        testCase "Provider endpoint validation rejects unsupported URL parts"
        <| fun () ->
            let wizard = enter initial |> step (choose ProviderPresets.compatible)

            for endpoint in
                [
                    "https://"
                    "http:///v1"
                    "ftp://example.test/v1"
                    "https://user@example.test/v1"
                    "https://example.test/v1?query"
                    "https://example.test/v1#part"
                ] do
                Expect.isNone (ProviderKind.normalizeEndpoint endpoint) endpoint

                let rejected = wizard |> step (edit Field.Endpoint endpoint) |> step Msg.Advance
                Expect.stringContains rejected.error.Value "HTTP or HTTPS Base URL" endpoint

            let endpoint = "  HTTPS://EXAMPLE.TEST:443/v1///  "
            Expect.equal (ProviderKind.normalizeEndpoint endpoint) (Some "https://example.test/v1") endpoint

            let accepted = wizard |> step (edit Field.Endpoint endpoint) |> step Msg.Advance

            match accepted.step with
            | Credential(ApiKey(provider, _)) ->
                Expect.equal provider.endpoint (Some(endpoint.Trim())) "the wizard keeps the trimmed draft"
            | _ -> failtest "Expected to advance with a valid endpoint."

        testCase "An invalid Base URL is visible in the provider card at twelve rows"
        <| fun () ->
            let wizard =
                enter initial
                |> step (choose ProviderPresets.compatible)
                |> step (edit Field.Endpoint "invalid")
                |> step Msg.Advance

            let message = wizard.error.Value
            Expect.stringContains message "HTTP or HTTPS Base URL" "endpoint validation"

            for columns in [ 35; 80 ] do
                let frame =
                    renderScenario palette ignore wizard columns 12 (SetupWizardView.layout columns 12 true) None

                let buffer, _ = draw columns 12 (focusScenario wizard) frame

                let visible =
                    [
                        for y in 0..11 do
                            for x in 0 .. columns - 1 do
                                if buffer[x, y].Style.Foreground = palette.Attention then
                                    yield buffer[x, y].Text
                    ]
                    |> String.concat ""

                Expect.stringContains (visible.Replace(" ", "")) (message.Replace(" ", "")) "whole wrapped error"

        testCase "Collapsed provider choices keep the same card and list bounds"
        <| fun () ->
            let start = enter SettingsFixtures.defaults

            for columns, rows in [ 120, 36; 80, 24; 160, 45; 60, 42; 90, 60; 30, 35; 29, 40 ] do
                for preview in [ true; false ] do
                    let layout = SetupWizardView.layout columns rows preview

                    let geometry choice =
                        let state = step (Msg.SelectProvider choice) start

                        let frame =
                            renderScenario
                                palette
                                ignore
                                state
                                columns
                                rows
                                layout
                                (if preview then Some Ui.empty else None)

                        let buffer, tree = draw columns rows (focusScenario state) frame
                        let lines = Array.init rows buffer.RowText
                        let top = lines |> Array.findIndex (fun line -> line.Contains "◇ Galatea")
                        let bottom = lines |> Array.findIndexBack (fun line -> line.Contains '╯')
                        let left = lines[top].IndexOf '╭'
                        let width = lines[bottom].IndexOf '╯' - left + 1

                        let expectedWidth =
                            match layout with
                            | SetupWizardView.Landscape(formWidth, _) -> min 58 formWidth
                            | _ -> min 66 (columns - 2)

                        Expect.equal width expectedWidth "card width"
                        let screen = String.concat "\n" lines

                        let body = ClientPanelScreenTestFixture.find "setup:body-2" tree
                        Expect.isFalse (UiLayout.isFocusable body.Element) "the provider body stays out of Tab order"

                        let region = UiLayout.tryFind (fun node -> node.Element.Key = "setup:region") tree

                        let regional =
                            match choice with
                            | ProviderChoice.Preset preset -> (ProviderPresets.internationalEndpoint preset).IsSome
                            | _ -> false

                        Expect.equal region.IsSome regional "region is only available on regional presets"

                        for button in Option.toList region do
                            let advanced = ClientPanelScreenTestFixture.find "setup:advanced" tree

                            let wrapRows =
                                if width - 4 < button.Bounds.Width + 1 + advanced.Bounds.Width then
                                    1
                                else
                                    0

                            Expect.equal advanced.Bounds.Y (button.Bounds.Y + wrapRows) "regional controls wrap to fit"

                        let label =
                            match choice with
                            | ProviderChoice.Existing name -> name
                            | ProviderChoice.Preset preset -> preset.label

                        let visibleLabel = if columns < 32 then label[..4] else label
                        Expect.stringContains screen ("❯ " + visibleLabel) "selected row is visible"
                        Expect.stringContains screen "[Continue]" "footer fits"
                        let list = ClientPanelScreenTestFixture.find "setup:providers" tree

                        Expect.stringContains
                            lines[list.Bounds.Y - 1]
                            "▐ Choose a provider."
                            "dialogue directly above list"

                        Expect.stringContains lines[bottom - 3] (String.replicate (width - 4) "─") "footer separator"

                        match choice with
                        | ProviderChoice.Preset preset when preset.kind <> ProviderKind.ChatGpt ->
                            Expect.stringContains screen "Base URL" "all API-key presets show their endpoint"
                            let input = ClientPanelScreenTestFixture.find "setup:Endpoint" tree
                            Expect.equal input.Clip.Height 1 "editor is visible"

                            match input.Element.Node with
                            | Edit(spec, false) ->
                                Expect.equal
                                    spec.Editor.Text
                                    (defaultArg preset.baseUrl "")
                                    "only explicit endpoints prefill the editor"

                                if preset.baseUrl.IsNone then
                                    let hint =
                                        if preset = ProviderPresets.compatible then
                                            "https://example.com/v1"
                                        else
                                            preset.kind.defaultBaseUrl + " (default)"

                                    let visible =
                                        hint
                                        |> Seq.truncate (input.Bounds.Width - spec.Prompt.Length)
                                        |> Seq.toArray
                                        |> String

                                    Expect.stringContains screen visible "empty field displays the correct placeholder"
                            | _ -> failtest "Expected an editable endpoint"
                        | ProviderChoice.Preset _ ->
                            let description =
                                if columns < 32 then
                                    "Sign-in Browser OAuth"
                                else
                                    "Sign-in Browser OAuth · no API key needed"

                            Expect.stringContains screen description "sign-in method"
                            Expect.stringContains screen "[Custom provider name]" "name is the only custom option"
                            let expanded = wizardScreen columns rows (step Msg.ToggleAdvanced state)

                            for copy in [ screen; expanded ] do
                                Expect.isFalse
                                    (copy.Contains "(default)"
                                     || copy.Contains("auth file", StringComparison.OrdinalIgnoreCase))
                                    "no endpoint or account-file jargon"
                        | _ -> Expect.isFalse (screen.Contains "Base URL") "no endpoint input"

                        left,
                        top,
                        width,
                        bottom - top + 1,
                        (ClientPanelScreenTestFixture.find "setup:providers" tree).Bounds

                    let bounds = providerChoices start.baseline |> List.map geometry |> List.distinct
                    Expect.hasLength bounds 1 "card position, size and list viewport stay fixed"

        testCase "Highlighting providers previews installed characters while preserving the pinned Grok fallback"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()

            let dto =
                SettingsFixtures.changeProvider
                    SettingsFixtures.defaults.config.providers.Value["openai"]
                    (Some ProviderKind.OpenAiCompat)
                    None
                    None
                    None
                    None

            let settings =
                { initial with
                    config =
                        { initial.config with
                            providers = Some(Map.ofList [ "work", dto; "my-qwen", dto ])
                        }
                }

            let mutable wizard = pickCharacter (fixture.Load()) settings 6

            let check choice expected =
                wizard <- highlight choice wizard
                Expect.equal (previewId wizard) (Some expected) "highlighted provider's character"
                Expect.equal wizard.preferences.companion.Mode (CompanionMode.Character "grok") "pinned until Continue"

            for preset, expected in
                [
                    ProviderPresets.anthropic, "claude"
                    ProviderPresets.chatGpt, "gpt"
                    ProviderPresets.deepSeek, "deepseek"
                    ProviderPresets.gemini, "gemini"
                    ProviderPresets.glm, "glm"
                    ProviderPresets.grok, "grok"
                    ProviderPresets.kimi, "kimi"
                    ProviderPresets.openAi, "gpt"
                    ProviderPresets.qwen, "qwen"
                    ProviderPresets.compatible, "grok"
                ] do
                check (ProviderChoice.Preset preset) expected

            check (ProviderChoice.Existing "my-qwen") "qwen"
            check (ProviderChoice.Existing "work") "grok"
            let _, unmatchedWork, _ = advanceWizard Msg.Advance wizard
            Expect.isEmpty unmatchedWork "an unmatched saved provider keeps the pin"

            wizard <-
                { wizard with
                    data =
                        { wizard.data with
                            packs = wizard.packs |> List.filter (fun pack -> pack.Id <> "claude")
                        }
                }

            check (ProviderChoice.Preset ProviderPresets.anthropic) "grok"
            let _, missingPackWork, _ = advanceWizard Msg.Advance wizard
            Expect.isEmpty missingPackWork "a missing pack cannot replace the pin"

        testCase "Continuing syncs the pin in place and ignores superseded companion saves"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let grok = pickCharacter (fixture.Load()) initial 6

            let advance preset expected wizard =
                match wizard |> highlight (ProviderChoice.Preset preset) |> advanceWizard Msg.Advance with
                | next, [ Effect.SaveCompanion(id, _, options) ], Continue ->
                    Expect.equal next.companionSync (Some(id, options)) "tracks this save"

                    Expect.equal
                        options
                        { wizard.preferences.companion with
                            Mode = CompanionMode.Character expected
                        }
                        "only the pin changes"

                    Expect.equal
                        next.preferences
                        wizard.preferences
                        "only confirmed preferences belong to the workspace"

                    Expect.equal (previewId next) (Some expected) "immediate credential preview"
                    next, id
                | _ -> failtest "expected a character sync"

            let credential, first = advance ProviderPresets.anthropic "claude" grok

            let confirmed =
                { grok.preferences with
                    companion = credential.companionSync.Value |> snd
                }

            let saved = Msg.CompanionSaved(first, Ok confirmed)
            let model = credential |> step (edit Field.Key "fixture") |> step Msg.Advance
            let back = step Msg.Back credential

            for current in [ credential; model; back ] do
                let client =
                    { ClientState.create "" "setup" with
                        companionPacks = current.data.packs
                        preferences = grok.preferences
                    }
                    |> PanelRouter.openPanel (PanelPage.Setup current.model)

                let applied, _ = apply (ClientEvent.Setup saved) client
                Expect.equal applied.preferences confirmed "confirmed preferences reach the workspace"
                Expect.equal applied.setup.Value.step current.step "keeps the current wizard step"
                Expect.isNone applied.setup.Value.companionSync "settled"

            let saving, id, _ = save model

            let launching =
                { ClientState.create "" "setup" with
                    companionPacks = saving.data.packs
                    preferences = grok.preferences
                }
                |> PanelRouter.openPanel (PanelPage.Setup saving.model)

            let launched, _ =
                apply (ClientEvent.Setup(Msg.Saved(id, Ok SettingsFixtures.defaults, None))) launching

            Expect.isNone launched.setup "model save launches immediately"

            Expect.equal launched.preferences grok.preferences "workspace keeps the confirmed pin on launch"

            for closed in
                [
                    launched
                    { launching with
                        companionPacks = credential.data.packs
                    }
                    |> PanelRouter.replaceTop (PanelPage.Setup credential.model)
                    |> send Msg.Cancel
                ] do
                Expect.isNone closed.setup "wizard closed before the reply"
                Expect.equal (send saved closed).preferences confirmed "late confirmation reaches workspace"
                let refused = send (Msg.CompanionSaved(first, Error "disk full")) closed
                Expect.equal refused.preferences grok.preferences "late failure preserves confirmed pin"
                Expect.stringContains refused.notice.Value "disk full" "late failure reaches workspace"

            let refused = step (Msg.CompanionSaved(first, Error "disk full")) credential
            Expect.equal refused.preferences grok.preferences "failure keeps the confirmed pin"
            advance ProviderPresets.anthropic "claude" (step Msg.Back refused) |> ignore

            let second, latest = advance ProviderPresets.qwen "qwen" back
            let earlierConfirmed = step saved second
            Expect.equal earlierConfirmed.preferences confirmed "earlier write confirms the disk baseline"
            Expect.equal earlierConfirmed.companionSync second.companionSync "newer sync remains pending"
            Expect.equal (previewId earlierConfirmed) (Some "qwen") "older write cannot undo the new preview"
            let failed = step (Msg.CompanionSaved(latest, Error "read-only")) earlierConfirmed
            Expect.equal failed.preferences confirmed "failed newer write keeps the last confirmation"
            Expect.equal failed.step second.step "sync failure is non-blocking"
            Expect.isNone failed.companionSync "failed save is settled"
            Expect.equal failed.error (Some "Couldn't save companion preferences. read-only") "visible failure"

            let rosterSave = back |> step Msg.Back |> step (Msg.PickTile 1)
            Expect.isNone rosterSave.companionSync "a new roster selection supersedes Step 2"

            Expect.equal
                (advanceWizard saved rosterSave)
                (updatePreferences (fun _ -> confirmed) rosterSave, [], PreferencesSaved confirmed)
                "earlier confirmation leaves the roster save in progress"

        testCase "Text only and PMX suppress provider previews and companion saves"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()

            let off =
                pickCompanion (fixture.Load()) initial (Msg.SelectCompanion CompanionMode.Off)

            let pinned = pickCharacter (fixture.Load()) initial 6

            let pmx =
                pinned
                |> updatePreferences (fun preferences ->
                    { preferences with
                        avatar = Some pmxOptions
                    })

            for wizard in [ off; pmx ] do
                for preset in [ ProviderPresets.anthropic; ProviderPresets.qwen ] do
                    let provider = highlight (ProviderChoice.Preset preset) wizard
                    let credential, work, _ = advanceWizard Msg.Advance provider
                    Expect.isNone (previewId provider) "no 2D stage"
                    Expect.isNone (previewId credential) "no 2D stage after Continue"
                    Expect.isEmpty work "no preference write"
                    Expect.equal credential.preferences wizard.preferences "keeps explicit preference"

        testCase "Other / Custom follows saved provider dialects and endpoints until a model matches"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let dto = SettingsFixtures.defaults.config.providers.Value["openai"]

            let saved =
                Map.ofList
                    [
                        "work", SettingsFixtures.changeProvider dto (Some ProviderKind.Anthropic) None None None None
                        "team-work",
                        SettingsFixtures.changeProvider
                            dto
                            (Some ProviderKind.OpenAiCompat)
                            (Some ProviderPresets.grok.baseUrl)
                            None
                            None
                            None
                    ]

            let settings =
                { initial with
                    config =
                        { initial.config with
                            providers = Some saved
                        }
                }

            let auto = pickCharacter (fixture.Load()) settings 4

            for choice, expected in
                [
                    ProviderChoice.Preset ProviderPresets.qwen, "qwen"
                    ProviderChoice.Existing "work", "claude"
                    ProviderChoice.Existing "team-work", "grok"
                ] do
                let provider = highlight choice auto
                let credential, work, _ = advanceWizard Msg.Advance provider
                Expect.equal (previewId provider) (Some expected) "provider preview"
                Expect.isEmpty work "Auto needs no preference write"
                Expect.equal credential.preferences.companion.Mode CompanionMode.Auto "Auto remains enabled"
                Expect.equal (previewId credential) (Some expected) "credential preview"

                let model = credential |> step (edit Field.Key "fixture") |> step Msg.Advance

                Expect.equal (stepIndex model) 4 "model editor"

                Expect.equal
                    (previewId (step (edit Field.ModelId "internal-model") model))
                    (Some expected)
                    "provider hint for a custom model"

                Expect.equal
                    (previewId (step (edit Field.ModelId "kimi-chat") model))
                    (Some "kimi")
                    "explicit model match takes precedence"

        testCase "Wizard editor pointer selections send only the selected text to the copy worker"
        <| fun () ->
            let provider = enter initial |> step Msg.ToggleAdvanced

            for field, initialState in
                [
                    Field.Endpoint, provider
                    Field.Name, provider
                    Field.ModelId, apiModel initial
                    Field.Key, enter initial |> step Msg.Advance
                ] do
                let mutable wizard = step (edit field "alpha beta") initialState
                let copies = ResizeArray<string>()

                let dispatch message =
                    let next, effects, _ = advanceWizard message wizard
                    wizard <- next

                    match message, effects with
                    | Msg.CopyFrameText text, [ Effect.Copy(id, payload) ] ->
                        Expect.equal (Some id, payload) (wizard.copyAttempt, text) "the wizard owns the copy"
                        copies.Add payload
                    | Msg.Edit _, [] -> ()
                    | _ -> failtestf "Unexpected editor message or effects for %O" field

                let view () =
                    renderScenario palette dispatch wizard 100 36 SetupWizardView.Compact None

                let key = SetupControls.key (string<Field> field)
                let _, tree = draw 100 36 key (view ())
                let node = ClientPanelScreenTestFixture.find key tree
                let bindings = ClientPanelScreenTestFixture.configured node

                Expect.equal
                    bindings.OnEditorPointerSelection.IsSome
                    (field <> Field.Key)
                    "only public fields bind copy"

                let root () = draw 100 36 key (view ()) |> snd
                UiDefaults.bind root ignore (fun () -> UiInteractionState.Empty) UiViewState.Empty ignore node bindings

                let point offset =
                    let x = TextWidth.measure "❯ " + offset

                    {
                        Column = node.Bounds.X + x
                        Row = node.Bounds.Y
                        LocalColumn = x
                        LocalRow = 0
                        Bounds = node.Bounds
                        Button = Left
                        Modifiers = Modifiers.None
                        ClickCount = 1
                    }

                let drag = bindings.Drag.Value(point 1) |> Option.get
                drag.Move(point 4)
                Expect.isEmpty copies "dragging waits for release"
                drag.Finish(point 4)
                bindings.DoubleClick.Value { point 7 with ClickCount = 2 }
                let expected = if field = Field.Key then [] else [ "lph"; "beta" ]
                Expect.sequenceEqual copies expected (string<Field> field)

        testCase "The setup API key field excludes its contents from frame and editor copy"
        <| fun () ->
            let credential =
                enter initial |> step Msg.Advance |> step (edit Field.Key "fixture")

            let frame =
                renderScenario palette ignore credential 80 24 SetupWizardView.Compact None

            let buffer, tree = draw 80 24 "setup:Key" frame
            let field = (ClientPanelScreenTestFixture.find "setup:Key" tree).Bounds
            Expect.stringContains (buffer.RowText field.Y) "•••••••" "key is masked"

            let selection =
                (CellSelection.Snapshot buffer).Extract(struct (field.X, field.Y), struct (field.Right - 1, field.Y))

            Expect.isNone selection "frame copy excludes the entire masked field"
            Expect.isEmpty (UiLayout.controlMetadata UiViewState.Empty tree |> snd) "editor copy is unavailable"

        testCase "Native API endpoints remain implicit until edited"
        <| fun () ->
            for preset in [ ProviderPresets.anthropic; ProviderPresets.openAi ] do
                let provider = enter initial |> step (choose preset)

                for endpoint in [ None; Some "https://gateway.test/v1" ] do
                    let edited =
                        endpoint
                        |> Option.map (fun url -> step (edit Field.Endpoint url) provider)
                        |> Option.defaultValue provider

                    let _, _, (_, sections) =
                        edited
                        |> step Msg.Advance
                        |> step (edit Field.Key "fixture")
                        |> step Msg.Advance
                        |> save

                    let dto =
                        sections
                        |> List.pick (function
                            | ConfigurationSection.Providers(Some providers) -> Some providers[preset.name]
                            | _ -> None)

                    Expect.equal dto.base_url endpoint "the saved provider preserves the endpoint choice"

        testCase "Escape returns one step with focus and interrupt exits every editable step"
        <| fun () ->
            let model =
                ClientState.create "/project" "draft"
                |> chatSettings
                |> act ClientAction.OpenSetup
                |> skipInClient
                |> send Msg.Advance
                |> send (edit Field.Key "fixture")
                |> send Msg.Advance

            let mutable state = model

            for number in [ 4; 3; 2 ] do
                Expect.equal (stepNumber state.setup.Value) number "current step"
                Expect.isNone (act ClientAction.DismissOrInterrupt state).setup "Ctrl+C exits immediately"
                state <- act ClientAction.Escape state
                Expect.equal (stepNumber state.setup.Value) (number - 1) "Escape returns one step"

                Expect.equal
                    state.interaction.terminal.FocusedKey
                    (state.panel.Value.ControlKey(focusScenario (scenario state)))
                    "focus follows the step"

            Expect.isNone (act ClientAction.Escape state).setup "Escape skips at the roster"

            let pmx, _ =
                startScenario
                    true
                    { ClientPreferences.defaults with
                        avatar = Some pmxOptions
                    }
                    (Some initial)

            let _, _, outcome = advanceWizard Msg.Escape pmx
            Expect.equal (stepIndex pmx, outcome) (2, Outcome.Cancel) "a configured PMX makes provider the first step"

        testCase "Model suggestions show the model ID followed by its source"
        <| fun () ->
            let settings =
                { initial with
                    provider_models = Map.ofList [ "anthropic", [ "configured-model" ] ]
                }

            let frame =
                renderScenario palette ignore (apiModel settings) 80 24 SetupWizardView.Compact None

            let _, tree = draw 80 24 "setup:ModelId" frame

            let modelList =
                UiLayout.tryFind
                    (fun node ->
                        match node.Element.Node with
                        | ListBox spec -> spec.ViewKey = Some "setup:models"
                        | _ -> false)
                    tree
                |> Option.defaultWith (fun () -> failtest "Missing model list")

            Expect.isFalse (UiLayout.isFocusable modelList.Element) "model list is non-focusable"

            match modelList.Element.Node with
            | ListBox spec ->
                let columns =
                    List.map2
                        (fun (row: string) split ->
                            let index, tone = Option.get split in row[.. index - 1].TrimEnd(), row[index..], tone)
                        (Seq.toList spec.Items)
                        (Seq.toList spec.ValueColumns)

                Expect.equal
                    columns
                    [
                        "configured-model", "configured", ListValueTone.Muted
                        ProviderPresets.anthropic.model.Value, "recommended", ListValueTone.Muted
                    ]
                    "ID at left, muted source at right"
            | _ -> failtest "Missing model list"

        testCase "Character choices prefill editable provider, credential and model fields"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()

            let pick = pickCharacter pack

            for index, name, url, model in
                [
                    0, "anthropic", "", "claude-opus-5-5"
                    1, "deepseek", "https://api.deepseek.com/v1", "deepseek-flash"
                    2, "gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.8-flash"
                    3, "glm", "https://open.bigmodel.cn/api/paas/v4", "glm-5.4"
                    6, "grok", "https://api.x.ai/v1", "grok-4.7"
                    7, "kimi", "https://api.moonshot.cn/v1", "kimi-k3.1-pro"
                    8, "qwen", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus"
                ] do
                let wizard = pick initial index

                Expect.equal
                    (wizard.providers.name.Text, wizard.providers.endpoint.Text)
                    (name, url)
                    "editable official defaults"

                let credential = step Msg.Advance wizard

                let modelStep = credential |> step (edit Field.Key "fixture") |> step Msg.Advance

                match modelStep.step with
                | Model form ->
                    Expect.equal
                        (resolvedModelOf modelStep form, form.query.Text)
                        (model, "")
                        "starter model highlighted with empty filter"
                | _ -> failtest "Expected model form"

                if (ProviderPresets.forCharacter name).IsSome then
                    let switched =
                        wizard
                        |> step (choose ProviderPresets.deepSeek)
                        |> step (choose ProviderPresets.compatible)

                    Expect.equal
                        (switched.providers.name.Text, switched.providers.endpoint.Text)
                        ("openai-compat", "")
                        "reselecting compatible starts fresh"

                    let custom =
                        switched
                        |> step (edit Field.Endpoint "https://example.test/v1")
                        |> step Msg.Advance

                    match custom.step with
                    | Credential(ApiKey(provider, _)) ->
                        Expect.equal provider.defaultModel None "no character defaults leak"
                    | _ -> failtest "Expected a custom provider"

            let chat = pick initial 5

            Expect.stringContains
                (wizardScreen 120 36 chat)
                "Sign-in Browser OAuth · no API key needed"
                "read-only sign-in method"

            match advanceWizard Msg.Advance chat with
            | pending, [ Effect.CheckRegistration(id, None) ], _ ->
                let modelStep =
                    pending
                    |> step (Msg.RegistrationChecked(id, registration LocalState.Ready))
                    |> step Msg.Advance

                match modelStep.step with
                | Model form ->
                    Expect.equal
                        (Some(resolvedModelOf modelStep form))
                        ProviderPresets.chatGpt.model
                        "GPT subscription starter"
                | _ -> failtest "Expected subscription model"
            | _ -> failtest "Expected default ChatGPT registration"

            let other = pick initial 4
            Expect.equal other.preferences.companion.Mode CompanionMode.Auto "center selects Auto"
            Expect.equal other.providers.endpoint.Text "" "custom endpoint starts blank"

            let customModel =
                other
                |> step (edit Field.Endpoint "https://example.test/v1")
                |> step Msg.Advance
                |> step (edit Field.Key "fixture")
                |> step Msg.Advance

            match customModel.step with
            | Model form ->
                Expect.equal (resolvedModelOf customModel form, form.query.Text) ("", "") "custom model starts blank"
            | _ -> failtest "Expected custom model form"

        testCase "Step 4 cycles the rendered OpenAI effort button through six tier styles"
        <| fun () ->
            let start =
                enter initial
                |> step (choose ProviderPresets.openAi)
                |> step Msg.Advance
                |> step (edit Field.Key "fixture")
                |> step Msg.Advance

            for background in [ Some(18uy, 20uy, 26uy); Some(250uy, 250uy, 250uy); None ] do
                let palette = TerminalTheme.createForBackground background
                let mutable wizard = start

                let colors = ResizeArray<Color>()
                let key = "setup:reasoning"

                for effort in [ "low"; "medium"; "high"; "xhigh"; "max"; "ultra" ] do
                    let dispatch msg = wizard <- step msg wizard

                    let view = renderScenario palette dispatch wizard 29 42 SetupWizardView.Compact None

                    let buffer, tree = drawWithPalette palette 29 42 key view
                    let button = Galatea.App.ClientConfigTestFixture.find key tree
                    let x, y = button.Bounds.X, button.Bounds.Y
                    let label = "Reasoning ‹ " + effort + " ›"
                    let tier = TerminalTheme.reasoningEffortStyle palette effort

                    let expected =
                        tier |> Style.withAttributes (TextAttributes.Bold ||| TextAttributes.Underline)

                    let unfocused, _ = drawWithPalette palette 29 42 (focusScenario wizard) view

                    for i in 0 .. label.Length - 1 do
                        Expect.equal unfocused[x + i, y].Style tier "unfocused tier"
                        Expect.equal buffer[x + i, y].Text (string label[i]) label
                        Expect.equal buffer[x + i, y].Style expected effort

                    let foreground = buffer[x, y].Style.Foreground
                    colors.Add foreground

                    Galatea.App.ClientConfigTestFixture.press "Right" button

                if background.IsSome then
                    Expect.equal (colors |> Seq.distinct |> Seq.length) 6 "every focused tier changes color"

        testCase "Step 4 resolves real tiers, carries edits across models and saves the selected level"
        <| fun () ->
            let wizard = apiModel initial
            let shown wizard = wizardScreen 100 36 wizard

            let saved wizard =
                let _, _, (_, sections) = save wizard

                sections
                |> List.pick (function
                    | ConfigurationSection.Model(Some dto) -> Some dto
                    | _ -> None)

            Expect.stringContains (shown wizard) "Reasoning ‹ medium ›" "Claude default"
            let edited = wizard |> step (Msg.CycleReasoning 1) |> step (Msg.CycleReasoning 1)
            Expect.equal (saved edited).reasoning_effort (Some "xhigh") "selected tier persisted"
            let snapped = step (edit Field.ModelId "claude-sonnet-4-6") edited
            Expect.equal (saved snapped).reasoning_effort (Some "high") "missing tier snaps to new default"

            for slug in [ "claude-3-5-haiku"; "team-private" ] do
                let changed = step (edit Field.ModelId slug) edited
                Expect.isFalse ((shown changed).Contains "Reasoning ‹") slug
                Expect.isNone (saved changed).reasoning_effort "no inherited effort"

            for preset, preferred in
                [
                    ProviderPresets.openAi, "low"
                    ProviderPresets.kimi, "max"
                    ProviderPresets.glm, "max"
                    ProviderPresets.deepSeek, "high"
                ] do
                let untouched =
                    enter initial
                    |> step (choose preset)
                    |> step Msg.Advance
                    |> step (edit Field.Key "fixture")
                    |> step Msg.Advance

                let dto = saved untouched
                Expect.equal (Some dto.model, dto.reasoning_effort) (preset.model, Some preferred) "untouched starter"

            let discoveryId =
                match wizard.step with
                | Model {
                            discovery = Some(AvailableModelState.Loading(id, _))
                        } -> id
                | _ -> failtest "Expected discovery"

            use response =
                System.Text.Json.JsonDocument.Parse(
                    """{"data":[{"id":"claude-opus-5-5","capabilities":{"effort":{"supported":true,"medium":{"supported":true},"high":{"supported":true}}}}]}"""
                )

            let models =
                Galatea.App.Providers.AnthropicModels.parseModels response.RootElement
                |> Result.defaultWith failtest

            Expect.equal
                (saved (step (Msg.ModelsLoaded(discoveryId, Ok models)) wizard)).reasoning_effort
                (Some "medium")
                "live tiers retain the Opus default"

        for preset in [ ProviderPresets.openAi; ProviderPresets.compatible ] do
            testCase ("Step 4 filters live gateway results and saves a custom ID for " + preset.name)
            <| fun () ->
                let url = "https://team.test/api/v1"

                let credential =
                    enter initial
                    |> step (choose preset)
                    |> step (edit Field.Endpoint url)
                    |> step Msg.Advance
                    |> step (edit Field.Key "fixture")

                let waiting, effects, _ = advanceWizard Msg.Advance credential

                let id =
                    match effects with
                    | [ Effect.DiscoverModels(id,
                                              LocalApiKey(dialect, endpoint, ApiDiscoveryCredential.Pasted "fixture")) ] ->
                        Expect.equal (dialect.kind, endpoint) (preset.kind, url) "draft endpoint"
                        id
                    | _ -> failtest "Expected gateway discovery"

                let screen wizard = wizardScreen 120 40 wizard
                Expect.stringContains (screen waiting) "Loading models from team.test" "load target"

                let models =
                    [
                        for slug, name in [ "one", "Large"; "two", "Medium"; "three", "LARGE Plus" ] ->
                            SettingsFixtures.availableModel slug name (Some [ "low"; "high" ]) (Some "high")
                    ]

                let loaded = step (Msg.ModelsLoaded(id, Ok models)) waiting

                let options (wizard: WizardScenario) =
                    match wizard.step with
                    | Model form -> modelOptions wizard form
                    | _ -> failtest "Expected step 4"

                let modelSavedWith message wizard =
                    let _, _, (_, sections) = saveWith message wizard

                    sections
                    |> List.pick (function
                        | ConfigurationSection.Model(Some dto) -> Some dto.model
                        | _ -> None)

                let partial = step (edit Field.ModelId "Larg") loaded
                let actions = ResizeArray<Msg>()

                let frame =
                    renderScenario palette actions.Add partial 110 40 SetupWizardView.Compact None

                let key = SetupControls.key "ModelId"
                let _, tree = draw 110 40 key frame

                let bindings =
                    ClientPanelScreenTestFixture.find key tree
                    |> ClientPanelScreenTestFixture.configured

                (bindings.TryFind(KeyPress.Of Key.Enter) |> Option.get) ()
                Expect.equal (Seq.exactlyOne actions) Msg.Advance "Enter saves the highlighted candidate directly"

                match partial.step with
                | Model form ->
                    Expect.equal (resolvedModelOf partial form) "one" "first matching catalog model is highlighted"
                    Expect.equal form.reasoningEffort (Some "high") "matched slug supplies the advertised effort"
                | _ -> failtest "Expected Step 4"

                Expect.equal (modelSavedWith Msg.Advance partial) "one" "Enter saves the highlighted match"

                Expect.equal
                    (modelSavedWith Msg.Advance (partial |> step (Msg.MoveModel 1) |> step (Msg.MoveModel 1)))
                    "Larg"
                    "selecting the custom candidate saves the typed ID"

                Expect.equal
                    (modelSavedWith Msg.Advance (step (edit Field.ModelId "private") loaded))
                    "private"
                    "unmatched custom ID"

                let exact = step (edit Field.ModelId "one") loaded

                Expect.equal
                    (options exact)
                    [ ModelCandidate.Catalog("one", "Large") ]
                    "exact slug match omits duplicate custom row"

                Expect.equal (modelSavedWith Msg.Advance exact) "one" "exact slug saves immediately"

                let navigated = loaded |> step (Msg.SelectModel 1) |> step (Msg.SelectModel 2)
                Expect.equal (options navigated) (options loaded) "arrows retain the full list"
                let filtered = step (edit Field.ModelId "LargE") navigated

                Expect.equal
                    (options filtered)
                    [
                        ModelCandidate.Catalog("one", "Large")
                        ModelCandidate.Catalog("three", "LARGE Plus")
                        ModelCandidate.Custom "LargE"
                    ]
                    "case-insensitive display name filter appends custom option"

                match filtered.step with
                | Model form ->
                    Expect.equal
                        (resolvedModelOf filtered form, selectedModelIndex (options filtered) form)
                        ("three", 1)
                        "previously selected catalog model stays highlighted when still matching"
                | _ -> failtest "Expected Step 4"

                Expect.stringContains (screen filtered) "2 matching models" "count"
                Expect.stringContains (screen filtered) "Use custom ID: LargE" "custom row visible"

                let cleared = step Msg.Escape filtered
                Expect.equal (stepIndex cleared) 4 "Esc clears active filter before leaving Step 4"
                Expect.equal (options cleared) (options loaded) "clearing restores all rows"

                match cleared.step with
                | Model form ->
                    Expect.equal
                        (resolvedModelOf cleared form, form.query.Text)
                        ("three", "")
                        "Esc preserves selected catalog model"
                | _ -> failtest "Expected Step 4"

                Expect.equal (stepIndex (step Msg.Escape cleared)) 3 "second Esc returns to Step 3"

                Expect.equal
                    (options (step (edit Field.ModelId "") filtered))
                    (options loaded)
                    "clearing restores all rows"

                Expect.stringContains
                    (screen (step Msg.RefreshModels filtered))
                    "Refreshing models from team.test"
                    "refresh target"

                let custom = step (edit Field.ModelId "team-private") filtered

                Expect.equal
                    (options custom)
                    [ ModelCandidate.Custom "team-private" ]
                    "0 catalog matches yields custom row"

                Expect.stringContains (screen custom) "No matching models." "custom ID notice"
                let pending, _, (_, sections) = save custom

                Expect.isTrue
                    (sections
                     |> List.exists (function
                         | ConfigurationSection.Model(Some m) -> m.model = "team-private"
                         | _ -> false))
                    "verbatim ID"

                let writing = step Msg.Advance navigated

                for wizard, status in [ writing, "Saving API key…"; pending, "Saving configuration…" ] do
                    let visible =
                        wizard
                        |> updateWizard (fun model ->
                            { model with
                                feedback = Some(Confirm "Copied.")
                            })
                        |> screen

                    Expect.stringContains visible status "feedback cannot mask saving"
                    Expect.isFalse (visible.Contains "LARGE Plus") "saving hides list"

                let failed = step (Msg.ModelsLoaded(id, Error "offline")) waiting
                Expect.stringContains (screen failed) "Could not fetch models (offline)." "failure"
                Expect.stringContains (screen failed) "[Refresh models]" "retry"

                Expect.stringContains
                    (screen (step (Msg.ModelsLoaded(id, Ok [])) waiting))
                    "No models returned by team.test"
                    "empty response"

                if preset = ProviderPresets.compatible then
                    let empty = step (Msg.ModelsLoaded(id, Ok [])) waiting
                    let frame = renderScenario palette ignore empty 80 24 SetupWizardView.Compact None
                    let _, tree = draw 80 24 "setup:ModelId" frame

                    let hasList =
                        UiLayout.tryFind
                            (fun node ->
                                match node.Element.Node with
                                | ListBox _ -> true
                                | _ -> false)
                            tree
                        |> Option.isSome

                    Expect.isFalse hasList "no redundant model list when catalog is empty"
                    Expect.stringContains (screen empty) "Enter a model ID" "plain Model ID placeholder"
                    Expect.equal (step Msg.Advance empty).error (Some "Enter a model ID.") "empty save fails cleanly"

                    let typed = step (edit Field.ModelId "manual-only") empty
                    Expect.equal (stepIndex (step Msg.Escape typed)) 3 "Esc leaves Step 4 immediately without a catalog"

        testCase "Step 4 retry keeps the submitted custom ID when discovery returns partial matches"
        <| fun () ->
            let saving, id, _ = apiModel initial |> step (edit Field.ModelId "team") |> save

            let retried =
                saving
                |> step (Msg.Saved(id, Error(SaveFailure.Refused "try again"), None))
                |> step (edit Field.Key "replacement")
                |> step Msg.Advance

            expectModelDraft "team" (Some ModelChoice.Custom) "team" retried

            retried
            |> completeModelDiscovery [ "team-large"; "other" ]
            |> expectModelDraft "team" (Some ModelChoice.Custom) "team"

        testCase "Step 4 keeps an explicit custom choice through discovery and refresh"
        <| fun () ->
            let selected =
                apiModel initial |> step (edit Field.ModelId "claude") |> step (Msg.MoveModel 1)

            expectModelDraft "claude" (Some ModelChoice.Custom) "claude" selected

            let loaded = completeModelDiscovery [ "claude-mini" ] selected
            expectModelDraft "claude" (Some ModelChoice.Custom) "claude" loaded

            let refreshed =
                loaded |> step Msg.RefreshModels |> completeModelDiscovery [ "claude-max" ]

            expectModelDraft "claude" (Some ModelChoice.Custom) "claude" refreshed

            refreshed
            |> step (edit Field.ModelId "clau")
            |> expectModelDraft "clau" (Some(ModelChoice.Catalog "claude-max")) "claude-max"

            refreshed
            |> step Msg.Escape
            |> expectModelDraft "" (Some(ModelChoice.Catalog "claude-max")) "claude-max"

            refreshed
            |> step Msg.RefreshModels
            |> completeModelDiscovery [ "claude-max"; "claude" ]
            |> expectModelDraft "claude" (Some(ModelChoice.Catalog "claude")) "claude"

        testCase "Step 4 save failures restore the submitted ID against the late catalog"
        <| fun () ->
            let refresh wizard =
                wizard |> completeModelDiscovery [ "team"; "other" ] |> step Msg.RefreshModels

            let writing, keyError =
                match apiModel initial |> refresh |> advanceWizard Msg.Advance with
                | writing, [ Effect.WriteKey(id, _, _) ], Continue -> writing, Msg.KeyWritten(id, Error "read only")
                | _ -> failtest "Expected a pending local key write"

            let saving, saveError =
                let editing =
                    enter SettingsFixtures.defaults |> step Msg.Advance |> step Msg.Advance

                match editing |> refresh |> advanceWizard Msg.Advance with
                | saving, [ Effect.Save(id, _, _, None) ], Continue ->
                    saving, Msg.Saved(id, Error(SaveFailure.Refused "read only"), None)
                | _ -> failtest "Expected a pending config save without a new key"

            for pending, failure in [ writing, keyError; saving, saveError ] do
                pending
                |> completeModelDiscovery [ "team-large"; "team" ]
                |> step failure
                |> expectModelDraft "" (Some(ModelChoice.Catalog "team")) "team"

                let custom = pending |> completeModelDiscovery [ "team-large" ] |> step failure
                expectModelDraft "team" (Some ModelChoice.Custom) "team" custom

                custom
                |> step Msg.RefreshModels
                |> completeModelDiscovery [ "team-plus" ]
                |> expectModelDraft "team" (Some ModelChoice.Custom) "team"

        testCase "Step 4 empty discovery refresh clears the previous catalog selection"
        <| fun () ->
            enter initial
            |> step (choose ProviderPresets.compatible)
            |> step (edit Field.Endpoint "https://team.test/v1")
            |> step Msg.Advance
            |> step (edit Field.Key "fixture")
            |> step Msg.Advance
            |> completeModelDiscovery [ "team" ]
            |> step Msg.RefreshModels
            |> completeModelDiscovery []
            |> expectModelDraft "" None ""

        testCase "Step 4 boundary navigation preserves feedback and the unedited model"
        <| fun () ->
            let starter = ProviderPresets.anthropic.model.Value

            for slugs, delta in [ [ "first"; "last" ], -1; [ "first"; starter ], 1 ] do
                let boundary =
                    apiModel initial
                    |> completeModelDiscovery slugs
                    |> updateWizard (fun model ->
                        { model with
                            feedback = Some(Problem "Retry setup.")
                        })

                match boundary.step with
                | Model form ->
                    Expect.isFalse form.modelEdited "the highlight came from discovery"
                    let index = selectedModelIndex (modelOptions boundary form) form
                    Expect.equal index (if delta < 0 then 0 else slugs.Length - 1) "at the boundary"
                | _ -> failtest "Expected the model editor"

                Expect.equal
                    (step (Msg.MoveModel delta) boundary)
                    boundary
                    "navigation leaves the draft and feedback intact"

        testCase "Step 4 exact slug query overrides prior catalog highlight without duplicating a custom row"
        <| fun () ->
            let waiting = apiModel initial

            let id =
                match waiting.step with
                | Model {
                            discovery = Some(AvailableModelState.Loading(id, _))
                        } -> id
                | _ -> failtest "Expected discovery"

            let models =
                [
                    for slug, label in [ "one", "One"; "one-mini", "One Mini"; "two", "Two" ] ->
                        SettingsFixtures.availableModel slug label None None
                ]

            let loaded = step (Msg.ModelsLoaded(id, Ok models)) waiting
            let onMini = step (Msg.SelectModel 1) loaded
            let partial = step (edit Field.ModelId "on") onMini

            match partial.step with
            | Model form ->
                Expect.equal
                    (resolvedModelOf partial form)
                    "one-mini"
                    "partial query preserves prior matching catalog row"

                Expect.equal
                    (modelOptions partial form)
                    [
                        ModelCandidate.Catalog("one", "One")
                        ModelCandidate.Catalog("one-mini", "One Mini")
                        ModelCandidate.Custom "on"
                    ]
                    "partial query includes custom candidate"
            | _ -> failtest "Expected Step 4"

            let exact = step (edit Field.ModelId "one") onMini

            match exact.step with
            | Model form ->
                Expect.equal (resolvedModelOf exact form) "one" "exact slug overrides prior highlight"

                Expect.equal
                    (modelOptions exact form)
                    [
                        ModelCandidate.Catalog("one", "One")
                        ModelCandidate.Catalog("one-mini", "One Mini")
                    ]
                    "exact slug omits duplicate custom row"
            | _ -> failtest "Expected Step 4"

            let actions = ResizeArray<Msg>()

            let altLeft wizard =
                let frame =
                    renderScenario palette actions.Add wizard 50 18 SetupWizardView.Compact None

                let _, tree = draw 50 18 "setup:ModelId" frame

                let bindings =
                    ClientPanelScreenTestFixture.find "setup:ModelId" tree
                    |> ClientPanelScreenTestFixture.configured

                (bindings.TryFind(KeyPress.Of(Key.Left, Modifiers.Alt)) |> Option.get) ()

            altLeft loaded
            Expect.sequenceEqual actions [ Msg.Back ] "Alt+Left goes Back with an empty filter"
            actions.Clear()
            altLeft (step (edit Field.ModelId "alpha beta") loaded)

            match Seq.toList actions with
            | [ Msg.Edit(Field.ModelId, editor) ] ->
                Expect.equal editor.Cursor 6 "Alt+Left moves one word left in a non-empty filter"
            | other -> failtestf "Unexpected non-empty Alt+Left result: %O" other

        for width, height, preview in [ 80, 24, false; 120, 36, true; 60, 42, true; 50, 16, false ] do
            let mode = if preview then " with preview" else ""

            testCase $"Step 4 keeps the model card and filter fixed at {width}x{height}{mode}"
            <| fun () ->
                let gateway =
                    enter initial
                    |> step (choose ProviderPresets.compatible)
                    |> step (edit Field.Endpoint "https://team.test/api/v1")
                    |> step Msg.Advance
                    |> step (edit Field.Key "fixture")
                    |> step Msg.Advance

                let models =
                    [ "team"; "team-mini"; yield! [ for index in 1..30 -> $"model-{index}" ] ]
                    |> List.map (fun slug ->
                        SettingsFixtures.availableModel
                            slug
                            slug
                            (if slug = "team" then Some [ "low"; "high" ] else Some [])
                            (if slug = "team" then Some "low" else None))

                let layout = SetupWizardView.layout width height preview
                let stage = if preview then Some Ui.empty else None
                let focus = "setup:ModelId"

                let render dispatch wizard =
                    renderScenario palette dispatch wizard width height layout stage
                    |> draw width height focus

                let keybarBounds tree =
                    let keybar =
                        tree
                        |> UiLayout.tryFind (fun node ->
                            match node.Element.Node with
                            | Label([ [ span ] ], Clip) -> span.Text.Contains(" · Esc", StringComparison.Ordinal)
                            | _ -> false)
                        |> Option.defaultWith (fun () -> failtest "Expected the Step 4 keybar")

                    keybar.Bounds

                let text (buffer: CellBuffer) =
                    Array.init height (fun row -> buffer.RowText(row).Trim().Trim('│').Trim())
                    |> String.concat " "

                let complete result (wizard: WizardScenario) =
                    match wizard.step with
                    | Model {
                                discovery = Some(AvailableModelState.Loading(id, _))
                            } -> step (Msg.ModelsLoaded(id, result)) wizard
                    | _ -> failtest "Expected model discovery"

                for waiting in [ gateway; apiModel initial ] do
                    let buffer, tree = render ignore waiting
                    let expected = modelCardBounds tree
                    Expect.stringContains (text buffer) "Loading models from" "discovery status"

                    for label, status, wizard in
                        [
                            "loaded", "team", complete (Ok models) waiting
                            "failed",
                            "Could not fetch models (temporarily unavailable). Enter a model ID.",
                            complete (Error "temporarily unavailable") waiting
                            "empty response", "No models returned by", complete (Ok []) waiting
                            "refreshing an empty response",
                            "Refreshing models from",
                            complete (Ok []) waiting |> step Msg.RefreshModels
                        ] do
                        let buffer, tree = render ignore wizard
                        Expect.equal (modelCardBounds tree) expected label
                        Expect.stringContains (text buffer) status label

                let loaded = complete (Ok models) gateway
                let _, loadedTree = render ignore loaded
                let expectedBounds = modelCardBounds loadedTree
                let expectedKeybar = keybarBounds loadedTree

                let verify label expectedText wizard =
                    let messages = ResizeArray<Msg>()
                    let buffer, tree = render messages.Add wizard
                    Expect.equal (modelCardBounds tree) expectedBounds label
                    let keybar = keybarBounds tree
                    Expect.equal keybar expectedKeybar label

                    let rows = Array.init height buffer.RowText

                    let dialogue =
                        rows |> Array.findIndex (fun row -> row.Contains "▐ Choose a default model.")

                    let summary = rows |> Array.findIndex (fun row -> row.Contains "◆ Provider")
                    let actions = rows |> Array.findIndex (fun row -> row.Contains "Save & launch")
                    let rule = actions - 1
                    Expect.equal (snd expectedBounds).Y (dialogue + 2) "the bordered editor follows the dialogue"
                    Expect.stringContains rows[rule] "────" "the footer separator is visible"
                    Expect.equal (rule - summary) 1 "summary is directly above the separator"
                    Expect.stringContains rows[keybar.Y] "Esc" "the keybar is visible"
                    Expect.stringContains (text buffer) expectedText label

                    let list =
                        tree
                        |> UiLayout.tryFind (fun node ->
                            match node.Element.Node with
                            | ListBox spec -> spec.ViewKey = Some "setup:models"
                            | _ -> false)
                        |> Option.get

                    let bindings =
                        ClientPanelScreenTestFixture.find focus tree
                        |> ClientPanelScreenTestFixture.configured

                    let press key =
                        messages.Clear()
                        (bindings.TryFind(KeyPress.Of key) |> Option.get) ()
                        Seq.exactlyOne messages

                    Expect.isGreaterThan list.Clip.Height 0 "the model list is visible"
                    let page = max 1 (list.Clip.Height - 1)
                    Expect.equal (press Key.PageDown) (Msg.MoveModel page) "PageDown uses the displayed height"
                    Expect.equal (press Key.PageUp) (Msg.MoveModel -page) "PageUp uses the displayed height"
                    list.Bounds, press

                let full, press = verify "unfiltered" "Reasoning ‹ low ›" loaded
                let unsupported = step (press Key.Down) loaded

                let unsupportedRows, press =
                    verify "reasoning unsupported" "❯ team-mini" unsupported

                Expect.equal unsupportedRows full "reasoning control keeps its row"
                let supported = step (press Key.Up) unsupported
                verify "reasoning restored" "Reasoning ‹ low ›" supported |> ignore

                let two = step (edit Field.ModelId "team") loaded
                let one = step (edit Field.ModelId "team-mini") two
                let custom = step (edit Field.ModelId "private-id") one

                for label, status, wizard in
                    [
                        "two matches", "2 matching models", two
                        "one match", "1 matching model", one
                        "custom ID", "No matching models. Enter saves custom ID.", custom
                    ] do
                    let list, _ = verify label status wizard
                    Expect.equal list full "filter count keeps the list origin and height"

                let cleared, _ = verify "filter cleared" "team-mini" (step Msg.Escape custom)
                Expect.equal cleared full "clearing the filter restores the same viewport"

                let withFeedback reason =
                    loaded
                    |> updateWizard (fun model ->
                        { model with
                            feedback = Some(Problem reason)
                        })

                let feedbackList, _ =
                    verify "one-row feedback" "Try again." (withFeedback "Try again.")

                Expect.equal feedbackList full "one-row feedback uses the reserved status row"

                let longFeedback =
                    withFeedback ("Try again. " + String.replicate 50 "The provider is temporarily unavailable. ")

                verify "scrolling feedback" "Try again." longFeedback |> ignore

                let _, tree = render ignore longFeedback
                let status = ClientPanelScreenTestFixture.find "setup:model-status" tree

                match status.Element.Node, status.Children with
                | Scroll _, [ content ] ->
                    Expect.isTrue status.Element.Focusable "overflowing feedback can receive focus"
                    Expect.isGreaterThan content.Bounds.Height status.Bounds.Height "feedback exceeds its viewport"
                | _ -> failtest "Expected a scroll viewport for overflowing feedback"

        testCase "Step 4 sizes a manual-only card to its content"
        <| fun () ->
            // Construct this state directly because ordinary provider credentials start discovery.
            let credential =
                ApiKey(
                    {
                        name = "manual"
                        kind = ProviderKind.ChatGpt
                        endpoint = None
                        defaultModel = None
                        existing = false
                    },
                    Paste(TextEditor "fixture")
                )

            let form =
                {
                    credential = credential
                    query = TextEditor ""
                    selected = None
                    modelEdited = false
                    reasoningEffort = None
                    reasoningEdited = false
                    discovery = None
                    save = Editing
                }

            let wizard =
                enter initial |> updateWizard (fun model -> { model with step = Model form })

            Expect.isNone (discoverySource wizard.model credential) "no discovery can populate the list"
            Expect.isEmpty (modelOptions wizard form) "no catalog to display"

            let cardHeight height =
                let frame =
                    renderScenario palette ignore wizard 80 height SetupWizardView.Compact None

                let _, tree = draw 80 height "setup:ModelId" frame
                let card, _ = modelCardBounds tree
                card.Height

            let compactHeight = cardHeight 24
            Expect.isLessThan compactHeight 24 "the card leaves unused terminal rows outside"
            Expect.equal (cardHeight 36) compactHeight "extra terminal rows leave the card height unchanged"

        testCase "Step 4 shows the saved unverified effort on a private model"
        <| fun () ->
            let config = SettingsFixtures.defaults

            let model =
                { config.config.model.Value with
                    model = "private"
                    reasoning_effort = Some "bespoke"
                }

            let baseline =
                { config with
                    config =
                        { config.config with
                            model = Some model
                        }
                    provider_models = Map.ofList [ model.provider, [ model.model ] ]
                }

            let wizard =
                enter baseline
                |> step (Msg.SelectProvider(ProviderChoice.Existing model.provider))
                |> step Msg.Advance
                |> step Msg.Advance

            Expect.stringContains
                (wizardScreen 120 40 wizard)
                "bespoke (saved · unverified for this model)"
                "visible before saving"
        testCase "Saved Anthropic discovery uses the host or the existing local credential reference"
        <| fun () ->
            for keyFile, keyEnv, credential in
                [
                    Some "/private/key", None, ApiDiscoveryCredential.Stored(CredentialSource.File "/private/key")
                    None, Some "TEAM_KEY", ApiDiscoveryCredential.Stored(CredentialSource.Environment "TEAM_KEY")
                ] do
                let url = "https://gateway.test/v1"

                let provider =
                    SettingsFixtures.provider ProviderKind.Anthropic (Some url) keyEnv keyFile None

                let baseline =
                    { initial with
                        config =
                            { initial.config with
                                providers = Some(Map.ofList [ "team", provider ])
                            }
                    }

                for attached in [ true; false ] do
                    let wizard =
                        startScenario attached ClientPreferences.defaults (Some baseline)
                        |> fst
                        |> skipCharacter
                        |> step (Msg.SelectProvider(ProviderChoice.Existing "team"))
                        |> step Msg.Advance

                    match advanceWizard Msg.Advance wizard with
                    | _, [ Effect.DiscoverModels(_, source) ], _ ->
                        Expect.equal
                            source
                            (if attached then
                                 HostRegistration(Some "team")
                             else
                                 LocalApiKey(ApiKeyDialect.Anthropic, url, credential))
                            "discovery follows saved credential"
                    | _ -> failtest "Expected Anthropic discovery"

        testCase "Testing a replacement Anthropic key keeps discovered capabilities private until save"
        <| fun () ->
            let provider =
                SettingsFixtures.provider ProviderKind.Anthropic None None (Some "/private/old.key") None

            let baseline =
                { initial with
                    config =
                        { initial.config with
                            providers = Some(Map.ofList [ "anthropic", provider ])
                        }
                }

            let old = SettingsFixtures.availableModel "private" "Old" (Some [ "old" ]) None

            let credential =
                { ClientState.create "/project" "draft" with
                    conversationDefaults = Some baseline
                }
                |> ClientState.cacheModels (Some baseline) "anthropic" [ old ]
                |> act ClientAction.OpenSetup
                |> skipInClient
                |> send (Msg.SelectProvider(ProviderChoice.Existing "anthropic"))
                |> send Msg.Advance
                |> send (Msg.SelectCredential CredentialChoice.Paste)
                |> send (edit Field.Key "fixture")

            let waiting, effects = apply (ClientEvent.Setup Msg.Advance) credential

            let id =
                effects
                |> List.pick (function
                    | ClientEffect.Setup(Effect.DiscoverModels(id,
                                                               LocalApiKey(ApiKeyDialect.Anthropic,
                                                                           url,
                                                                           ApiDiscoveryCredential.Pasted "fixture"))) ->
                        Expect.equal url ProviderKind.Anthropic.defaultBaseUrl "configured endpoint"
                        Some id
                    | _ -> None)

            let live =
                SettingsFixtures.availableModel "private" "Custom" (Some [ "tiny"; "large" ]) (Some "large")

            let loaded = waiting |> send (Msg.ModelsLoaded(id, Ok [ live ]))

            let cached (state: ClientSnapshot) =
                (state.availableModels[Some "anthropic"].state.models.Value
                 |> List.find (fun model -> model.slug = "private"))

            Expect.equal (cached loaded) old "testing leaves saved account tiers available"
            let cancelled = loaded |> send Msg.Escape |> send Msg.Cancel
            Expect.isNone cancelled.setup "wizard closed"
            Expect.equal (cached cancelled) old "cancel retains saved account tiers"

            let refreshing = loaded |> send Msg.RefreshModels
            let saving, operation, _ = save (scenario refreshing)

            let savedProvider =
                SettingsFixtures.changeProvider
                    provider
                    None
                    None
                    (Some None)
                    (Some(Some "/private/anthropic.key"))
                    None

            let saved =
                { baseline with
                    config =
                        { baseline.config with
                            providers = Some(Map.ofList [ "anthropic", savedProvider ])
                        }
                }

            let committed, effects =
                attachWizard saving loaded
                |> apply (ClientEvent.Setup(Msg.Saved(operation, Ok saved, None)))

            Expect.equal (cached committed) live "successful save publishes the replacement account"

            let projectReadId =
                effects
                |> List.pick (function
                    | ClientEffect.Send(Request.Settings(id, SettingsRequest.Get(Some "/project"))) -> Some id
                    | _ -> None)

            for providers in [ Some(Map.ofList [ "anthropic", provider ]); None ] do
                let refreshed, _ =
                    apply
                        (ClientEvent.Received(
                            ServerFrame.Reply(
                                projectReadId,
                                HostReply.Settings(
                                    { saved with
                                        config =
                                            { saved.config with
                                                providers = providers
                                            }
                                    }
                                )
                            )
                        ))
                        committed

                Expect.isFalse
                    (refreshed.availableModels.ContainsKey(Some "anthropic"))
                    "changed or removed definition drops capabilities"

            Expect.stringContains (wizardScreen 100 36 (scenario loaded)) "Reasoning ‹ large ›" "live default"

            let disabled =
                { live with
                    reasoning_levels = Some []
                    slug = ProviderPresets.anthropic.model.Value
                }

            let unsupported = waiting |> send (Msg.ModelsLoaded(id, Ok [ disabled ]))

            Expect.isFalse
                ((wizardScreen 100 36 (scenario unsupported)).Contains "Reasoning ‹")
                "live refusal overrides catalog"

        testCase "ChatGPT discovery reconciles the GPT starter, selection and saved model with user edits"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let provider = pickCharacter (fixture.Load()) initial 5
            let checking = step Msg.Advance provider

            let credential =
                match checking.step with
                | Credential(ChatGpt(_, Checking id)) ->
                    step (Msg.RegistrationChecked(id, registration LocalState.Ready)) checking
                | _ -> failtest "Expected ChatGPT registration check"

            let discovering = step Msg.Advance credential

            let form, id =
                match discovering.step with
                | Model({
                            discovery = Some(AvailableModelState.Loading(id, _))
                        } as form) -> form, id
                | _ -> failtest "Expected visible model discovery"

            let retryVisible wizard =
                (wizardScreen 80 24 wizard).Contains "[Refresh models]"

            Expect.isFalse (retryVisible discovering) "no retry while loading"

            for result in [ Ok []; Error "offline" ] do
                Expect.isTrue
                    (retryVisible (step (Msg.ModelsLoaded(id, result)) discovering))
                    "retry unavailable models"

            let starter = ProviderPresets.chatGpt.model.Value
            Expect.equal (resolvedModelOf discovering form) starter "GPT character prefills the subscription starter"

            for input, slugs, expectedModel, expectedQuery, selected in
                [
                    None, [ "first"; "second" ], "first", "", 0
                    None, [ "first"; starter ], starter, "", 1
                    Some "custom", [ "first"; "second" ], "custom", "custom", 0
                    Some " second ", [ "first"; "second" ], "second", " second ", 0
                    Some "   ", [ "first"; "second" ], "first", "   ", 0
                ] do
                let editing =
                    match input with
                    | Some value -> step (edit Field.ModelId value) discovering
                    | None -> step (Msg.Edit(Field.ModelId, form.query.MoveLeft())) discovering

                let models =
                    slugs
                    |> List.map (fun slug -> SettingsFixtures.availableModel slug slug None None)

                let loaded = step (Msg.ModelsLoaded(id, Ok models)) editing
                Expect.isFalse (retryVisible loaded) "a populated list needs no retry button"

                match loaded.step with
                | Model current ->
                    Expect.equal
                        (resolvedModelOf loaded current,
                         current.query.Text,
                         selectedModelIndex (modelOptions loaded current) current)
                        (expectedModel, expectedQuery, selected)
                        "resolved model, query, and highlight"
                | _ -> failtest "Expected model selection"

                let _, _, (_, sections) = save loaded

                let saved =
                    sections
                    |> List.pick (function
                        | ConfigurationSection.Model(Some binding) -> Some binding.model
                        | _ -> None)

                Expect.equal saved expectedModel "Enter saves the resolved model"

            let saving, _, _ = save discovering

            let late =
                step (Msg.ModelsLoaded(id, Ok [ SettingsFixtures.availableModel "late" "Late" None None ])) saving

            match late.step with
            | Model current ->
                Expect.equal (resolvedModelOf late current) starter "late discovery preserves the submitted binding"
            | _ -> failtest "Expected pending save"

        testCase "Saved compatible providers retain character defaults and the configured credential variable"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()

            for index, providerName, endpoint, model in
                [
                    2, "gemini", "https://proxy.example/v1", "gemini-3.8-flash"
                    3, "international", "  HTTPS://API.Z.AI:443/api/paas/v4///  ", "glm-5.4"
                ] do
                let dto =
                    SettingsFixtures.changeProvider
                        SettingsFixtures.defaults.config.providers.Value["openai"]
                        (Some ProviderKind.OpenAiCompat)
                        (Some(Some endpoint))
                        (Some(Some "TEAM_API_KEY"))
                        (Some None)
                        None

                let settings =
                    { initial with
                        config =
                            { initial.config with
                                providers = Some(Map.ofList [ providerName, dto ])
                            }
                    }

                let wizard = pickCharacter pack settings index

                Expect.equal
                    wizard.providers.choice
                    (ProviderChoice.Existing providerName)
                    "character matches saved provider"

                let credential = step Msg.Advance wizard

                match credential.step with
                | Credential(ApiKey(provider, ExistingEnv("TEAM_API_KEY", false))) ->
                    Expect.equal provider.defaultModel (Some model) "saved proxy retains the starter model"
                | _ -> failtest "Expected saved environment variable"

                let modelStep = step Msg.Advance credential

                match modelStep.step with
                | Model form ->
                    Expect.equal
                        (resolvedModelOf modelStep form, form.query.Text)
                        (model, "")
                        "saved provider supplies the character starter"
                | _ -> failtest "Expected model selection"

        testCase "A character-matched proxy keeps its endpoint and credential when saving the starter model"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()

            for env, file in [ Some "TEAM_KEY", None; None, Some "/private/team.key" ] do
                let dto =
                    SettingsFixtures.provider ProviderKind.OpenAiCompat (Some "https://proxy.example/v1") env file None

                let name = "team-gemini"

                let settings =
                    { initial with
                        config =
                            { initial.config with
                                providers = Some(Map.ofList [ name, dto ])
                            }
                    }

                let wizard = pickCharacter pack settings 2
                Expect.equal wizard.providers.choice (ProviderChoice.Existing name) "tile reuses the proxy"
                let _, _, (_, sections) = wizard |> step Msg.Advance |> step Msg.Advance |> save

                match sections with
                | [ ConfigurationSection.Providers(Some providers); ConfigurationSection.Model(Some binding) ] ->
                    Expect.equal providers[name] dto "the saved endpoint and credential reference are preserved"

                    Expect.equal
                        (binding.provider, Some binding.model)
                        (name, ProviderPresets.gemini.model)
                        "starter model for this character"
                | _ -> failtest "Expected the saved provider and model binding"

        testCase "Attached setup focus releases manual scrolling and reveals the provider name"
        <| fun () ->
            let state =
                ClientState.create "/project" "draft"
                |> chatSettings
                |> act ClientAction.OpenSetup
                |> skipInClient

            let panel = state.panel.Value
            let key = panel.ControlKey << SetupControls.key
            let terminal = state.interaction.terminal

            let scrolled =
                { terminal with
                    FocusedKey = key "advanced"
                    FocusedBounds = { X = 2; Y = 4; Width = 12; Height = 1 }
                    View = terminal.View.WithManualScroll(key "body-2", 0)
                }

            let expanded =
                ClientTransition.commitTerminal scrolled state |> send Msg.ToggleAdvanced

            let focus = expanded.interaction.terminal

            Expect.equal
                (focus.FocusedKey, focus.FocusedRegion)
                (key "Name", FocusRegion.Panel.key)
                "advanced action focuses the new input"

            Expect.equal focus.FocusedBounds { Rect.Empty with X = -1; Y = -1 } "discard prior control geometry"
            Expect.isEmpty focus.View.ManualScrolls "allow focused input to scroll into view"

            let bounds =
                {
                    X = 0
                    Y = 0
                    Width = 40
                    Height = 10
                }

            let frame =
                SetupWizardView.renderWithGallery
                    panel.ControlKey
                    (fun _ _ _ _ -> None)
                    expanded.setupData
                    palette
                    ignore
                    expanded.setup.Value
                    bounds.Width
                    bounds.Height
                    SetupWizardView.Compact
                    None

            let visible view =
                let tree = UiLayout.arrange view focus.FocusedKey frame bounds bounds
                (ClientPanelScreenTestFixture.find focus.FocusedKey tree).Clip.Height

            Expect.equal (visible scrolled.View) 0 "manual scroll would hide the editor"
            Expect.equal (visible focus.View) 1 "newly focused editor is visible"

        testCase "Advanced options describe fields available for each provider at wide and narrow widths"
        <| fun () ->
            for preset, wide, narrow in
                [
                    ProviderPresets.compatible, "Custom provider name", "Custom name"
                    ProviderPresets.chatGpt, "Custom provider name", "Custom name"
                    ProviderPresets.deepSeek, "Custom provider name", "Custom name"
                ] do
                let provider = enter initial |> step (choose preset)

                for width, label in [ 80, wide; 22, narrow ] do
                    Expect.stringContains
                        (wizardScreen width 40 provider)
                        ("[" + label + "]")
                        "visible fields match the caption"

        testCase "Stage nameplate shows only the character name at every width"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()

            for width in [ 8; 20; 21; 22; 60 ] do
                let stage = SetupWizardView.stage palette width 12 pack Ui.empty
                let cells, _ = draw width 12 "" stage
                let line = cells.RowText 11
                let name = if width = 8 then "Wha…" else pack.DisplayName
                Expect.equal (line.Trim()) ("◇ " + name) "only the name and marker appear"
                Expect.isTrue cells[1, 11].NoSelect "nameplate is excluded from copies"


        testCase "A saved ChatGPT registration that cannot query models prompts for sign-in"
        <| fun () ->
            Fixtures.withDirectorySync "wizard-sign-in-" (fun directory ->
                let path = Path.Combine(directory, "auth.json")

                let config =
                    TestJson.text (
                        TestJson.objectValue
                            [
                                "providers",
                                box (
                                    (TestJson.objectValue
                                        [
                                            "team",
                                            box (
                                                (TestJson.objectValue
                                                    [ "kind", box ("chatgpt"); "auth_file", box (path) ])
                                            )
                                        ])
                                )
                            ]
                    )

                File.WriteAllText(Config.configurationPath directory, config)

                let host =
                    ClientSettings.State(directory, Config.parse config |> Result.defaultWith failtest)

                let expired: Providers.ChatGptOAuth.Tokens =
                    {
                        accessToken = "access"
                        refreshToken = None
                        idToken = "id"
                        expiresAt = DateTimeOffset.UtcNow.AddHours(-1.)
                        scopes = [ Providers.ChatGptOAuth.permission ]
                    }

                for tokens in [ None; Some expired ] do
                    Providers.ChatGptCredentials.write
                        path
                        {
                            clientId = "oaiapp_test"
                            subject = "subject"
                            email = None
                            tokens = tokens
                        }
                    |> Result.defaultWith (fst >> _.message >> failtest)

                    let snapshot = host.Get(None, []) |> Result.defaultWith failtest
                    Expect.isFalse snapshot.provider_readiness["team"].credential_present "unusable registration"
                    let screen = wizardScreen 100 30 (enter snapshot)
                    let row = screen.Split('\n') |> Array.find (fun row -> row.Contains "❯ team")
                    Expect.stringContains screen "○ 3 Sign-in" "saved OAuth provider breadcrumb"
                    Expect.stringContains row "! sign in" "saved subscription needs sign-in"
                    Expect.isFalse (row.Contains "✓ ready") "no ready badge")

        testCase "Busy credential and model cards show status in place of navigation shortcuts"
        <| fun () ->
            let checking =
                enter initial |> step (choose ProviderPresets.chatGpt) |> step Msg.Advance

            Expect.stringContains (wizardScreen 29 42 checking) "◆ 3 Sign-in" "compact OAuth breadcrumb"
            Expect.stringContains (wizardScreen 100 30 checking) "◆ 3 Sign-in" "OAuth credential breadcrumb"

            let status = wizardScreen 100 30 checking
            Expect.stringContains status "● ChatGPT · Checking saved sign-in…" "registration check has a body"
            Expect.stringContains status "Esc back · Ctrl+C exit" "available keys while checking"
            Expect.isFalse (status.Contains "Enter continue") "no inactive advance shortcut"

            let signing =
                match checking.step with
                | Credential(ChatGpt(_, Checking id)) ->
                    checking
                    |> step (Msg.RegistrationChecked(id, registration LocalState.SignedOut))
                    |> step Msg.Advance
                | _ -> failtest "Expected a registration check"

            let saving, _, _ = apiModel initial |> save

            let writing =
                enter initial
                |> step Msg.Advance
                |> step (edit Field.Key "fixture-key")
                |> step Msg.Advance
                |> step Msg.Advance

            Expect.stringContains (wizardScreen 100 30 signing) "● ChatGPT · Starting sign-in…" "no prompt yet"
            Expect.stringContains (wizardScreen 100 30 signing) "Esc cancel" "sign-in remains cancellable"

            let cancelling = signing |> step Msg.Escape |> wizardScreen 80 24
            Expect.stringContains cancelling "Cancelling sign-in…" "dialogue reports pending cancellation"
            Expect.equal (cancelling.Split("Cancelling").Length - 1) 1 "cancellation appears exactly once"
            Expect.isFalse (cancelling.Contains "[Cancel sign-in]") "cancellation is already pending"

            for wizard, status in [ writing, "Saving API key…"; saving, "Saving configuration…" ] do
                let screen = wizardScreen 100 30 wizard
                Expect.stringContains screen status "active operation is visible"

                for ignored in [ "Esc"; "Ctrl+C"; "Enter continue"; "Ctrl+S" ] do
                    Expect.isFalse (screen.Contains ignored) "busy step hides ignored controls"

        testCase "An installed pack reloads the workspace catalog as soon as its download finishes"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let wizard = companionStep () |> step Msg.Download

            let job =
                match wizard.step with
                | Companion { activity = Downloading job } -> job
                | _ -> failtest "Expected transfer"

            let state =
                { ClientState.create "" "setup" with
                    companionPacks = wizard.data.packs
                }
                |> PanelRouter.openPanel (PanelPage.Setup wizard.model)

            let id, spec = job.active |> Map.toSeq |> Seq.head
            let pack = { fixture.Load() with Id = spec.Id }

            let complete = ClientEvent.Setup(Msg.DownloadFinished(id, Ok pack))

            let count effects =
                effects
                |> List.filter (function
                    | ClientEffect.ReloadCompanionPacks -> true
                    | _ -> false)
                |> List.length

            let cancelled = send Msg.Escape state
            let partial, effects = apply complete cancelled
            Expect.equal (count effects) 1 "completion during cancellation publishes the partial installation"

            let partial =
                job.active.Remove id
                |> Map.fold (fun state key _ -> send (Msg.DownloadFinished(key, Error "cancelled")) state) partial

            Expect.isNone (send Msg.Escape partial).setup "the roster can now close"
            Expect.equal (apply complete (PanelRouter.pop state) |> snd |> count) 1 "late success also reloads"

            Expect.equal
                (apply (ClientEvent.Setup(Msg.DownloadFinished(id, Error "cancelled"))) cancelled
                 |> snd
                 |> count)
                0
                "failure has nothing to reload"

        testCase "Sign-in ignores stale prompts and completions and honors a completed exchange during cancellation"
        <| fun () ->
            let checking =
                enter initial |> step (choose ProviderPresets.chatGpt) |> step Msg.Advance

            let credential =
                match checking.step with
                | Credential(ChatGpt(_, Checking id)) ->
                    step (Msg.RegistrationChecked(id, registration LocalState.SignedOut)) checking
                | _ -> failtest "Expected registration check"

            let signing, effects, _ = advanceWizard Msg.Advance credential

            let id =
                match effects with
                | [ Effect.Login(id, _, _, _) ] -> id
                | _ -> failtest "Expected sign-in"

            Expect.equal
                (focusTransition (Some Msg.Advance) (Some credential) signing)
                (Some "setup:cancel-login")
                "can cancel before prompt"

            let prompt =
                {
                    url = "http://127.0.0.1:1234/continue/test"
                    sshCommand = None
                    browserOpened = false
                }

            for columns, rows in [ 120, 36; 80, 24 ] do
                let url = "http://127.0.0.1:54321/continue/" + String.replicate 43 "a"

                let ssh =
                    "ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:54321:127.0.0.1:54321 user@server"

                for command in [ None; Some ssh ] do
                    let focus = "setup:cancel-login"

                    let message =
                        Msg.LoginPromptReady(
                            id,
                            { prompt with
                                url = url
                                sshCommand = command
                            }
                        )

                    let active = step message signing

                    Expect.equal
                        (focusTransition (Some message) (Some signing) active)
                        None
                        "the prompt preserves focus on cancel"

                    let layout = SetupWizardView.layout columns rows true

                    let frame = renderScenario palette ignore active columns rows layout (Some Ui.empty)

                    let buffer, tree = draw columns rows focus frame
                    let lines = Array.init rows buffer.RowText

                    let flattened =
                        lines
                        |> Array.map (fun line -> line.Replace("│", "").Replace(" ", ""))
                        |> String.concat ""

                    Expect.stringContains flattened url "wrapped link is entirely visible beside the stage"

                    match command with
                    | Some value ->
                        Expect.stringContains flattened (value.Replace(" ", "")) "wrapped tunnel is entirely visible"
                    | None ->
                        Expect.stringContains flattened "Openthislinkinyourbrowsertosignin." "manual browser fallback"

                    let locate (value: string) =
                        let y = lines |> Array.findIndex (fun line -> line.Contains value)
                        lines[y].IndexOf(value, StringComparison.Ordinal), y

                    for value in
                        [
                            "Waiting for sign-in"
                            "Sign-in link"
                            "Expires in 5 minutes."
                            "Select text to copy"
                            (if command.IsSome then
                                 "Forward the port"
                             else
                                 "Open this link")
                            if command.IsSome then
                                "SSH tunnel"
                        ] do
                        let x, y = locate value
                        Expect.isTrue buffer[x, y].NoSelect "status, labels and hints are excluded"

                    let x, y = locate "http://"
                    Expect.equal buffer[x, y].Style.Link url "OSC 8 target"
                    Expect.isFalse buffer[x, y].NoSelect "URL is selectable"
                    Expect.isFalse (flattened.Contains "[Copy") "copy buttons removed"

                    let body = ClientPanelScreenTestFixture.find "setup:body-3" tree
                    Expect.isFalse (UiLayout.isFocusable body.Element) "a sign-in body that fits stays out of Tab order"

                    let cancel = ClientPanelScreenTestFixture.find "setup:cancel-login" tree
                    Expect.equal cancel.Clip cancel.Bounds "cancel is fully visible beside the stage"

            for stale in
                [
                    Msg.LoginPromptReady(Guid.NewGuid(), prompt)
                    Msg.CopyFinished(Guid.NewGuid(), Ok ClipboardDelivery.Native)
                    Msg.LoginFinished(Guid.NewGuid(), registration LocalState.Ready, LoginOutcome.SignedIn true)
                ] do
                let next, work, _ = advanceWizard stale signing
                Expect.isTrue (obj.ReferenceEquals(signing, next)) "no state change"
                Expect.isEmpty work "no stale work"
                Expect.isNone (focusTransition (Some stale) (Some signing) next) "focus is preserved"

            for cancel in [ Msg.CancelLogin; Msg.Escape; Msg.Cancel ] do
                let cancelling, work, _ = advanceWizard cancel signing
                Expect.equal work [ Effect.CancelLogin id ] "cancel the active operation"
                let again, work, _ = advanceWizard cancel cancelling
                Expect.isEmpty work "cancel only once"

                let settled =
                    step (Msg.LoginFinished(id, registration LocalState.SignedOut, LoginOutcome.Cancelled)) again

                Expect.equal settled.step credential.step "restore retry"
                Expect.equal settled.feedback (Some(Notice "Sign-in cancelled.")) "informational feedback"
                Expect.isNone settled.error "cancellation is not an error"

                let failed =
                    step
                        (Msg.LoginFinished(
                            id,
                            registration LocalState.SignedOut,
                            LoginOutcome.Failed "Could not store redemption."
                        ))
                        cancelling

                Expect.equal
                    failed.error
                    (Some "Could not store redemption.")
                    "redemption failure survives cancellation"

                let lateCopy = step (Msg.CopyFinished(id, Ok ClipboardDelivery.Native)) failed

                Expect.equal lateCopy.error failed.error "late delivery cannot erase the sign-in failure"

                for status, label in
                    [
                        LocalState.SignedOut, "Signed out"
                        LocalState.Expired, "Sign-in expired"
                        LocalState.Invalid, "Couldn’t read saved sign-in"
                    ] do
                    let observed = registration status

                    let next, work, _ =
                        advanceWizard (Msg.LoginFinished(id, observed, LoginOutcome.SignedIn false)) signing

                    Expect.equal next.error (Some label) "surface the status actually read"

                    match next.step with
                    | Credential(ChatGpt(_, Registered current)) -> Expect.equal current observed "remain on Step 3"
                    | _ -> failtest "Expected retryable Step 3"

                    Expect.isEmpty work "unready status does not start discovery"

                let consent =
                    step
                        (Msg.LoginFinished(id, registration LocalState.ConsentRequired, LoginOutcome.SignedIn false))
                        cancelling

                Expect.equal (stepIndex consent) 3 "keep the consent action"
                Expect.isNone consent.feedback "completed exchange wins"

                match
                    advanceWizard
                        (Msg.LoginFinished(id, registration LocalState.Ready, LoginOutcome.SignedIn true))
                        cancelling
                with
                | model, [ Effect.DiscoverModels _ ], Continue ->
                    Expect.equal (stepIndex model) 4 "successful redemption advances"
                    Expect.isTrue model.restart "preserve account change"
                | _ -> failtest "Expected model discovery"

        testCaseTask "Login handoff waits for mailbox capacity and survives a rejected tryPost"
        <| fun () ->
            task {
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                let prompt =
                    {
                        url = "http://127.0.0.1:1234/continue/test"
                        sshCommand = None
                        browserOpened = false
                    }

                let pending =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let capacity =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let delivered =
                    TaskCompletionSource<Msg>(TaskCreationOptions.RunContinuationsAsynchronously)

                let tasks = Collections.Concurrent.ConcurrentBag<Task>()

                let services =
                    { fixtureServices initial with
                        chatGptStatus = fun _ -> registration LocalState.SignedOut
                        chatGptLogin =
                            fun show _ _ _ token ->
                                task {
                                    show prompt
                                    do! Task.Delay(Timeout.Infinite, token)
                                    return LoginOutcome.Cancelled
                                }
                    }

                let post action (token: CancellationToken) =
                    task {
                        pending.TrySetResult() |> ignore
                        do! capacity.Task.WaitAsync token
                        action ()
                    }

                let preferenceWriter = new ClientPreferences.Writer()

                let worker =
                    SetupWizardRunner.Worker(
                        services,
                        post,
                        (fun _ -> false),
                        (fun _ _ -> failtest "Unexpected copy"),
                        tasks.Add,
                        timeout.Token,
                        preferenceWriter
                    )

                let id = Guid.NewGuid()
                worker.Run(Effect.Login(id, None, false, []), (fun msg -> delivered.TrySetResult(msg) |> ignore))
                do! pending.Task.WaitAsync timeout.Token
                Expect.isFalse delivered.Task.IsCompleted "blocked mailbox"
                capacity.SetResult()
                let! msg = delivered.Task.WaitAsync timeout.Token
                Expect.equal msg (Msg.LoginPromptReady(id, prompt)) "handoff delivered once capacity returns"
                worker.Run(Effect.CancelLogin id, (fun msg -> delivered.TrySetResult(msg) |> ignore))
                do! Task.WhenAll(tasks.ToArray()).WaitAsync timeout.Token
            }

        for kind, expectedError in
            [
                "Malformed", "ChatGPT credential file must be valid UTF-8."
                "FIFO", "ChatGPT credentials must be a regular file owned by the current user."
            ] do
            testCaseTask $"{kind} OAuth sidecars settle a cancelled Step 3 and allow retry"
            <| fun () ->
                Fixtures.withDirectory "wizard-sidecars" (fun directory ->
                    task {
                        let config = Path.Combine(directory, "auth.json")
                        let host = Path.Combine(directory, "chatgpt", "host-id")
                        Fixtures.createPrivateDirectory (Path.GetDirectoryName host |> nonNull)

                        for sidecar in [ host; config + ".pending-client" ] do
                            if kind = "FIFO" then
                                use fifo = Process.Start("mkfifo", [ sidecar ])
                                do! fifo.WaitForExitAsync()
                                Expect.equal fifo.ExitCode 0 "created the FIFO"
                            else
                                File.WriteAllBytes(sidecar, [| 0xffuy |])

                            File.SetUnixFileMode(sidecar, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

                            let providerServices: Providers.ChatGptLogin.Services =
                                {
                                    hostId =
                                        fun _ ->
                                            Task.FromResult(
                                                if sidecar = host then
                                                    Providers.ChatGptCredentials.readText host
                                                else
                                                    Ok "test-host"
                                            )
                                    openBrowser =
                                        fun _ _ -> failtest "Malformed registration should precede browser launch"
                                    grant = fun _ _ -> failtest "Unexpected grant"
                                    signingKeys = fun _ -> failtest "Unexpected keys"
                                }

                            let login _ path consent token =
                                Providers.ChatGptLogin.loginWith providerServices path consent token

                            let services =
                                { fixtureServices initial with
                                    chatGptStatus = fun _ -> registration LocalState.SignedOut
                                    chatGptLogin = fun _ _ -> SetupCommand.loginWith login ignore directory config
                                }

                            let replies = ResizeArray<Msg>()
                            let tasks = ResizeArray<Task>()

                            let preferenceWriter = new ClientPreferences.Writer()

                            let worker =
                                SetupWizardRunner.Worker(
                                    services,
                                    (fun apply _ -> task { apply () }),
                                    (fun _ -> false),
                                    (fun _ _ -> failtest "Unexpected copy"),
                                    tasks.Add,
                                    CancellationToken.None,
                                    preferenceWriter
                                )

                            let checking =
                                enter initial |> step (choose ProviderPresets.chatGpt) |> step Msg.Advance

                            let credential =
                                match checking.step with
                                | Credential(ChatGpt(_, Checking id)) ->
                                    step (Msg.RegistrationChecked(id, registration LocalState.SignedOut)) checking
                                | _ -> failtest "Expected registration check"

                            let signing, work, _ = advanceWizard Msg.Advance credential
                            List.iter (fun effect -> worker.Run(effect, replies.Add)) work
                            do! Task.WhenAll tasks
                            let settled = step (Seq.exactlyOne replies) (step Msg.CancelLogin signing)

                            Expect.equal settled.error (Some expectedError) "sidecar error reaches Step 3"

                            Expect.equal settled.step credential.step "restores the sign-in button"
                            File.Delete sidecar
                    })

        testCaseTask "A refused save reports the path of a key that could not be discarded"
        <| fun () ->
            task {
                let pending, id, (version, sections) = save (apiModel initial)
                let path = "/private/anthropic.key"

                let services =
                    { fixtureServices initial with
                        save = fun _ _ _ -> Task.FromResult(Error(SaveFailure.Refused "Refused."))
                        discardKey = fun _ -> Error "Permission denied."
                    }

                let replies = ResizeArray<Msg>()
                let tasks = ResizeArray<Task>()

                let preferenceWriter = new ClientPreferences.Writer()

                let worker =
                    SetupWizardRunner.Worker(
                        services,
                        (fun apply _ -> task { apply () }),
                        (fun _ -> false),
                        (fun _ _ -> failtest "Unexpected copy"),
                        tasks.Add,
                        CancellationToken.None,
                        preferenceWriter
                    )

                worker.Run(Effect.Save(id, version, sections, Some path), replies.Add)
                do! Task.WhenAll tasks
                let settled = step (Seq.exactlyOne replies) pending

                for part in [ path; "Refused."; "Permission denied." ] do
                    Expect.stringContains settled.error.Value part "refusal and cleanup details reach the card"
            }

        testCaseTask "Wizard copy reports native delivery and clipboard errors"
        <| fun () ->
            task {
                let replies = ResizeArray<Msg>()
                let tasks = ResizeArray<Task>()
                let copied = ResizeArray<string>()

                let copy text _ =
                    copied.Add text

                    Task.FromResult(
                        if text = "link" then
                            Ok ClipboardDelivery.Native
                        else
                            Error "Clipboard unavailable."
                    )

                let preferenceWriter = new ClientPreferences.Writer()

                let worker =
                    SetupWizardRunner.Worker(
                        fixtureServices initial,
                        (fun action _ -> task { action () }),
                        (fun _ -> false),
                        copy,
                        tasks.Add,
                        CancellationToken.None,
                        preferenceWriter
                    )

                let id = Guid.NewGuid()

                let checking =
                    enter initial |> step (choose ProviderPresets.chatGpt) |> step Msg.Advance

                let state =
                    match checking.step with
                    | Credential(ChatGpt(provider, _)) ->
                        checking
                        |> updateWizard (fun model ->
                            { model with
                                step =
                                    Credential(
                                        ChatGpt(
                                            provider,
                                            SigningIn(id, registration LocalState.SignedOut, None, false)
                                        )
                                    )
                            })
                    | _ -> failtest "Expected ChatGPT"

                for text, expected, feedback, tone in
                    [
                        "link", "✓ Copied.", Confirm "✓ Copied.", palette.Accent
                        "other", "Clipboard unavailable.", CopyProblem "Clipboard unavailable.", palette.Attention
                    ] do
                    let pending, effects, _ = advanceWizard (Msg.CopyFrameText text) state
                    List.iter (fun effect -> worker.Run(effect, replies.Add)) effects
                    do! Task.WhenAll tasks
                    let next = step replies[replies.Count - 1] pending
                    Expect.equal next.feedback (Some feedback) "delivery feedback"

                    let frame =
                        renderScenario palette ignore next 80 24 (SetupWizardView.layout 80 24 true) None

                    let buffer, _ = draw 80 24 (focusScenario next) frame
                    let lines = Array.init 24 buffer.RowText

                    let y =
                        lines
                        |> Array.findIndex (fun line -> line.Contains(expected, StringComparison.Ordinal))

                    let x = lines[y].IndexOf(expected, StringComparison.Ordinal)

                    for i in x .. x + TextWidth.measure expected - 1 do
                        Expect.equal buffer[i, y].Style.Foreground tone "feedback color"
                        Expect.isTrue buffer[i, y].NoSelect "sign-in feedback stays outside the selection"

                Expect.sequenceEqual copied [ "link"; "other" ] "original text reaches clipboard"
            }

        testCaseTask "Standalone clipboard writes finish in submission order and drain on cancellation"
        <| fun () ->
            task {
                for cancel in [ false; true ] do
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    use lifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token)

                    let firstStarted =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let releaseFirst =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let secondStarted =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let writes = Collections.Concurrent.ConcurrentQueue<string>()
                    let tasks = ResizeArray<Task>()

                    let copy text (token: CancellationToken) =
                        task {
                            if text = "first" then
                                firstStarted.SetResult()
                                do! releaseFirst.Task.WaitAsync(token)
                            else
                                secondStarted.SetResult()

                            writes.Enqueue text
                            return Ok ClipboardDelivery.Native
                        }

                    let clipboardWriter = new ClientClipboard.ClipboardWriter(copy, lifetime.Token)
                    let preferenceWriter = new ClientPreferences.Writer()

                    let worker =
                        SetupWizardRunner.Worker(
                            fixtureServices initial,
                            (fun action _ -> task { action () }),
                            (fun _ -> false),
                            (fun text token -> clipboardWriter.Write(text, token)),
                            tasks.Add,
                            lifetime.Token,
                            preferenceWriter
                        )

                    worker.Run(Effect.Copy(Guid.NewGuid(), "first"), ignore)
                    do! firstStarted.Task.WaitAsync(timeout.Token)
                    worker.Run(Effect.Copy(Guid.NewGuid(), "second"), ignore)
                    let! _ = Task.WhenAny(secondStarted.Task, Task.Delay(150, timeout.Token))

                    if cancel then
                        lifetime.Cancel()
                    else
                        releaseFirst.SetResult()

                    do! Task.WhenAll(tasks).WaitAsync(timeout.Token)
                    do! clipboardWriter.Close()

                    Expect.sequenceEqual
                        (writes.ToArray())
                        (if cancel then [] else [ "first"; "second" ])
                        "clipboard writes"

                    Expect.equal secondStarted.Task.IsCompleted (not cancel) "shutdown skips queued clipboard access"
            }

        testCase "A successful wizard retry clears a clipboard error and preserves an endpoint validation error"
        <| fun () ->
            let copy result wizard =
                let pending = step (Msg.CopyFrameText "link") wizard
                step (Msg.CopyFinished(pending.copyAttempt.Value, result)) pending

            let provider = enter initial |> step (choose ProviderPresets.compatible)
            let failed = copy (Error "Clipboard busy.") provider
            Expect.equal failed.error (Some "Clipboard busy.") "copy error is visible"
            let retried = copy (Ok ClipboardDelivery.Native) failed
            Expect.equal retried.feedback (Some(Confirm "✓ Copied.")) "retry replaces the error"
            Expect.isNone retried.error "no outstanding error"

            let invalid = provider |> step (edit Field.Endpoint "invalid") |> step Msg.Advance
            let problem = Some(Problem invalid.error.Value)

            for result in [ Error "Clipboard busy."; Ok ClipboardDelivery.Native ] do
                Expect.equal (copy result invalid).feedback problem "validation survives clipboard receipts"

        testCase "Only the current wizard copy may report a receipt"
        <| fun () ->
            let original = enter initial
            let first = step (Msg.CopyFrameText "first") original
            let second = step (Msg.CopyFrameText "second") first

            let complete id =
                Msg.CopyFinished(id, Ok ClipboardDelivery.Native)

            Expect.equal (step (complete first.copyAttempt.Value) second) second "late copy"

            let withError =
                second
                |> updateWizard (fun model ->
                    { model with
                        feedback = Some(Problem "Login failed.")
                    })

            Expect.equal
                (step (complete second.copyAttempt.Value) withError).feedback
                withError.feedback
                "active problem"

            let client =
                { ClientState.create "" "setup" with
                    companionPacks = original.data.packs
                }
                |> PanelRouter.openPanel (PanelPage.Setup original.model)

            let copying, effects =
                apply (ClientEvent.Setup(Msg.CopyFrameText "selected")) client

            let id = copying.setup.Value.copyAttempt.Value
            Expect.equal effects [ ClientEffect.Setup(Effect.Copy(id, "selected")) ] "attached copy owns its receipt"
            let finish result = send (Msg.CopyFinished(id, result))

            for result, expected in
                [
                    Ok ClipboardDelivery.Native, Confirm "✓ Copied."
                    Ok ClipboardDelivery.Terminal, Confirm "✓ Sent to terminal clipboard."
                    Error "Busy.", CopyProblem "Busy."
                ] do
                let next = finish result copying
                Expect.equal next.setup.Value.feedback (Some expected) "attached wizard feedback"
                Expect.equal next.feedback client.feedback "the main footer receives no wizard receipt"

            let failed = send (Msg.OperationNotice "Login failed.") copying

            Expect.equal
                (finish (Ok ClipboardDelivery.Terminal) failed).setup.Value.error
                (Some "Login failed.")
                "later problem survives"

            let reopened = attachWizard original copying

            Expect.equal
                (finish (Ok ClipboardDelivery.Native) reopened).setup
                reopened.setup
                "receipt cannot enter a new wizard"

        testCaseTask "Overlapping character syncs leave the latest pin in tui.json"
        <| fun () ->
            Fixtures.withDirectory "setup-companion-sync" (fun directory ->
                task {
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let services = SetupCommand.services directory false

                    let first =
                        { ClientPreferences.defaults.companion with
                            Mode = CompanionMode.Character "claude"
                        }

                    let latest =
                        { first with
                            Mode = CompanionMode.Character "qwen"
                        }

                    let started =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let services =
                        { services with
                            saveCompanion =
                                fun baseline options ->
                                    task {
                                        if options = first then
                                            started.SetResult()
                                            do! release.Task.WaitAsync(timeout.Token)

                                        return! services.saveCompanion baseline options
                                    }
                        }

                    let tasks = ResizeArray<Task>()

                    let preferenceWriter = new ClientPreferences.Writer()

                    let worker =
                        SetupWizardRunner.Worker(
                            services,
                            (fun action _ -> task { action () }),
                            (fun _ -> false),
                            (fun _ _ -> failtest "unexpected copy"),
                            tasks.Add,
                            timeout.Token,
                            preferenceWriter
                        )

                    worker.Run(Effect.SaveCompanion(Guid.NewGuid(), CompanionOptions.defaults, first), ignore)
                    do! started.Task.WaitAsync(timeout.Token)
                    worker.Run(Effect.SaveCompanion(Guid.NewGuid(), first, latest), ignore)
                    release.TrySetResult() |> ignore
                    do! Task.WhenAll(tasks).WaitAsync(timeout.Token)

                    do! preferenceWriter.Close()

                    let saved =
                        ClientPreferences.load (Path.Combine(directory, "tui.json"))
                        |> Result.defaultWith failtest

                    Expect.equal saved.companion latest "disk reflects the last confirmed choice"
                })

        testCaseTask "A cancelled download owns its token until the installer unwinds"
        <| fun () ->
            task {
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                let started =
                    TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)

                let resume =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let first = List.head CompanionReleaseCatalog.all

                let services =
                    { fixtureServices initial with
                        install =
                            fun spec progress token ->
                                task {
                                    if spec = first then
                                        let report () =
                                            progress
                                                {
                                                    DownloadedBytes = 1L
                                                    TotalBytes = Some spec.Bytes
                                                }

                                        report ()
                                        started.SetResult token
                                        do! resume.Task.WaitAsync timeout.Token

                                        Expect.isTrue
                                            (token.WaitHandle.WaitOne(0))
                                            "token remains usable during cancellation"

                                        report ()

                                    return Error "installer returned"
                                }
                    }

                let tasks = ResizeArray<Task>()
                let replies = Collections.Concurrent.ConcurrentQueue<Msg>()
                let mutable attempts = 0

                let preferenceWriter = new ClientPreferences.Writer()

                let worker =
                    SetupWizardRunner.Worker(
                        services,
                        (fun action _ -> task { action () }),
                        (fun _ ->
                            Interlocked.Increment(&attempts) |> ignore
                            false),
                        (fun _ _ -> failtest "unexpected copy"),
                        tasks.Add,
                        timeout.Token,
                        preferenceWriter
                    )

                let id = Guid.NewGuid()
                worker.Run(Effect.Download(id, first), replies.Enqueue)
                let! token = started.Task.WaitAsync timeout.Token
                worker.Run(Effect.CancelDownload id, replies.Enqueue)
                worker.Run(Effect.Download(Guid.NewGuid(), CompanionReleaseCatalog.all[1]), replies.Enqueue)
                resume.SetResult()
                do! Task.WhenAll(tasks).WaitAsync timeout.Token

                Expect.equal
                    attempts
                    1
                    "a full progress queue allows the installer to continue and cancelled progress is skipped"

                Expect.isTrue
                    (replies
                     |> Seq.exists (function
                         | Msg.DownloadFinished(doneId, Error "Download cancelled.") when doneId = id -> true
                         | _ -> false))
                    "cancellation is delivered reliably"

                Expect.throwsT<ObjectDisposedException>
                    (fun () -> token.WaitHandle |> ignore)
                    "task disposed its source"

                worker.Run(Effect.CancelDownload id, replies.Enqueue)
            }

        testCase "Pack discovery shows a compact checking card before the first local result"
        <| fun () ->
            let wizard = startScenario true ClientPreferences.defaults (Some initial) |> fst

            let frame = renderScenario palette ignore wizard 80 24 SetupWizardView.Compact None

            let buffer, _ = draw 80 24 "" frame
            let screen = Array.init 24 buffer.RowText |> String.concat "\n"
            Expect.stringContains screen "Checking local companions…" "local discovery in progress"
            Expect.isFalse (screen.Contains "Download") "no download offer or explanation flashes"
        testCaseTask "Scan diagnostics reach both the download offer and installed roster"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                let start = startScenario true ClientPreferences.defaults (Some initial) |> fst

                for packs in [ []; [ { fixture.Load() with Id = "claude" } ] ] do
                    let issue = "Unreadable pack: broken"

                    let services =
                        { fixtureServices initial with
                            companionPacks = fun () -> packs, [ issue ]
                        }

                    let tasks = ResizeArray<Task>()
                    let replies = ResizeArray<Msg>()

                    let preferenceWriter = new ClientPreferences.Writer()

                    let worker =
                        SetupWizardRunner.Worker(
                            services,
                            (fun apply _ -> task { apply () }),
                            (fun _ -> false),
                            (fun _ _ -> failtest "unexpected copy"),
                            tasks.Add,
                            CancellationToken.None,
                            preferenceWriter
                        )

                    worker.Run(Effect.DiscoverPacks start.packScan.Value, replies.Add)
                    do! Task.WhenAll tasks
                    let next = step (Seq.exactlyOne replies) start
                    Expect.equal next.packDiagnostics [ issue ] "scan details survive discovery"
                    Expect.stringContains (wizardScreen 120 36 next) issue "both Step 1 layouts show the warning"
            }
        testCase "Cold-start card identifies the roster and keeps the download decision in view"
        <| fun () ->
            let wizard = companionStep ()

            for width, height in [ 120, 36; 50, 18 ] do
                let frame =
                    renderScenario palette ignore wizard width height SetupWizardView.Compact None

                let buffer, tree = draw width height "setup:download" frame
                let lines = Array.init height buffer.RowText
                let screen = String.concat "\n" lines

                let row (value: string) =
                    lines |> Array.findIndex (fun line -> line.Contains value)

                let top = row "╭─ ◇ Galatea"
                let left = lines[top].IndexOf '╭'
                let right = lines[top].IndexOf '╮'

                let contents y =
                    lines[y].Substring(left + 1, right - left - 1).Trim()

                Expect.equal (screen.Split("Galatea").Length - 1) 1 "one title in the border"
                Expect.isFalse (screen.Contains "G A L A T E A") "no letter-spaced duplicate"
                Expect.isFalse (screen.Contains "Living in") "no tagline"
                let body = ClientPanelScreenTestFixture.find "setup:roster-body" tree
                Expect.equal body.Children.Head.Bounds.Height body.Bounds.Height "all copy fits without scrolling"
                let actions = row "[Download 8 companions]"
                Expect.stringContains lines[actions] "[Skip · Text only]" "both complete action labels fit"
                let keys = row "Enter confirm · Tab switch · Esc skip"
                Expect.isLessThan keys (row "╯") "keybar inside the card"

                if height = 36 then
                    let heading = row "Character companions"
                    let roster = row "Claude · DeepSeek · Gemini · GLM · GPT · Grok · Kimi · Qwen"
                    let credit = row "Art by ZipZipPipe · CC-BY-NC-SA-4.0 & author sharing statement"
                    let rule = row (String.replicate 62 "─" + "  │")
                    Expect.equal (right - left + 1) 68 "card width"
                    Expect.isTrue (lines[heading].TrimEnd().EndsWith "1 / 4  │") "step indicator against right padding"

                    Expect.equal
                        (row "Download 8 animated 2D companions (26.4 MiB)")
                        (heading + 2)
                        "space after heading"

                    Expect.equal (row "only.") (roster - 2) "space after description"
                    Expect.equal credit (roster + 1) "credit directly below roster"
                    Expect.equal (rule, actions, keys) (credit + 2, credit + 4, credit + 6) "footer spacing"

                    for y in
                        [
                            top + 1
                            heading + 1
                            roster - 1
                            credit + 1
                            rule + 1
                            actions + 1
                            keys + 1
                        ] do
                        Expect.equal (contents y) "" "empty inner padding or section spacer"

        testCase "Only an entirely failed download batch offers a fresh batch retry"
        <| fun () ->
            let start = startScenario true ClientPreferences.defaults (Some initial) |> fst
            let offer = step (Msg.PackScanFailed(start.packScan.Value, "scan failed")) start

            Expect.stringContains
                (wizardScreen 100 36 offer)
                "[Download 8 companions]"
                "an unrelated error is a first offer"

            let rec failDownloads (state: WizardScenario) =
                match state.step with
                | Companion { activity = Downloading job } ->
                    let id, _ = Map.minKeyValue job.active
                    failDownloads (step (Msg.DownloadFinished(id, Error "offline")) state)
                | _ -> state

            let failed = offer |> step Msg.Download |> failDownloads

            Expect.stringContains
                (wizardScreen 100 36 failed)
                "[Retry · Download 8 companions]"
                "failed batch offers retry"

            match (step Msg.Download failed).step with
            | Companion {
                            activity = Downloading job
                            failures = failures
                        } ->
                Expect.isEmpty failures "retry starts with fresh status"
                Expect.equal job.active.Count 4 "retry fills the available slots"
            | _ -> failtest "Expected a fresh batch"

        testCase "Cold-start and download confirmation keep both actions visible in short viewports"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let start, _ = startScenario true ClientPreferences.defaults (Some initial)

            let confirm =
                start
                |> step (Msg.PacksDiscovered(start.packScan.Value, [ fixture.Load() ], []))
                |> step (Msg.PickTile 5)

            for width, height in [ 20, 10; 32, 10; 50, 18 ] do
                for wizard, secondary in [ companionStep (), "skip"; confirm, "back" ] do
                    let wizard =
                        wizard
                        |> updateWizard (fun model ->
                            { model with
                                feedback = Some(Problem(String.replicate 30 "long notice "))
                            })

                    let frame =
                        renderScenario palette ignore wizard width height SetupWizardView.Compact None

                    let buffer, tree = draw width height "" frame

                    for key in [ "download"; secondary ] do
                        let button = ClientPanelScreenTestFixture.find ("setup:" + key) tree

                        match button.Element.Node with
                        | Button spec ->
                            Expect.stringContains
                                (buffer.RowText button.Bounds.Y)
                                ("[" + spec.Label + "]")
                                "complete action label inside viewport"
                        | _ -> failtest "Expected button"

        testCase "A missing tile requires consent and installs only the chosen release"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()

            let start, _ = startScenario true ClientPreferences.defaults (Some initial)

            let wall = step (Msg.PacksDiscovered(start.packScan.Value, [ pack ], [])) start
            let confirm, effects, _ = advanceWizard (Msg.PickTile 5) wall
            Expect.isEmpty effects "selection displays consent before fetching bytes"

            let frame = renderScenario palette ignore confirm 80 24 SetupWizardView.Compact None

            let buffer, _ = draw 80 24 "setup:download" frame
            let copy = [ for y in 0..23 -> buffer.RowText y ] |> String.concat "\n"

            for expected in [ "GPT"; "MiB"; "ZipZipPipe"; "sharing statement" ] do
                Expect.stringContains copy expected "consent details"

            match advanceWizard Msg.Download confirm with
            | downloading, [ Effect.Download(id, release) ], _ ->
                Expect.equal release.Id "gpt" "only requested release"

                match advanceWizard (Msg.DownloadFinished(id, Ok { pack with Id = "gpt" })) downloading with
                | saving, [ Effect.SaveCompanion(id, _, options) ], _ ->
                    let provider =
                        step
                            (Msg.CompanionSaved(
                                id,
                                Ok
                                    { start.preferences with
                                        companion = options
                                    }
                            ))
                            saving

                    Expect.equal
                        provider.providers.choice
                        (ProviderChoice.Preset ProviderPresets.chatGpt)
                        "GPT suggests subscription sign-in even with an OpenAI key present"
                | _ -> failtest "Expected preference save"
            | _ -> failtest "Expected download"

        testCase "Ring geometry, reveal and controls survive portrait, wide, short and narrow layouts"
        <| fun () ->
            use fixture = new CompanionPackFixture.PackFixture()
            let pack = fixture.Load()
            let start, _ = startScenario true ClientPreferences.defaults (Some initial)

            let packs =
                CompanionReleaseCatalog.all
                |> List.map (fun release -> { pack with Id = release.Id })

            let wall = step (Msg.PacksDiscovered(start.packScan.Value, packs, [])) start
            Expect.equal (focusScenario wall) "setup:tile-4" "center has initial focus"
            let center = wizardScreen 120 36 wall
            Expect.stringContains center "Ollama · OpenRouter · any API" "custom model description"
            Expect.isFalse (center.Contains "Enter to configure") "no duplicate custom selection hint"
            let focused = wall |> step (Msg.FocusTile 0) |> step (Msg.ChangeDisplay 1)

            for w, h, layout in
                [
                    180, 40, SetupRosterView.Strip
                    120, 36, SetupRosterView.Grid
                    60, 42, SetupRosterView.Grid
                    60, 26, SetupRosterView.Grid
                    80, 24, SetupRosterView.Compact
                    50, 18, SetupRosterView.Compact
                ] do
                Expect.equal (SetupRosterView.geometry w h) layout "layout threshold"
                let requests = ResizeArray<string * bool>()

                let tile _ _ (pack: CompanionPack) shadow =
                    requests.Add(pack.Id, shadow)
                    None

                let screen =
                    renderScenarioGallery tile palette ignore focused w h SetupWizardView.Compact None

                let buffer, tree = draw w h (focusScenario focused) screen

                let node i =
                    (ClientPanelScreenTestFixture.find $"setup:tile-%d{i}" tree).Bounds

                let copy = [ for y in 0 .. h - 1 -> buffer.RowText y ] |> String.concat "\n"

                for spec in CompanionReleaseCatalog.all do
                    Expect.stringContains copy (tileName spec) "all eight release labels"

                if layout <> SetupRosterView.Compact then
                    Expect.stringContains copy "◆ Ready" "the focused tile shows readiness"
                    Expect.equal (copy.Split("Ready").Length - 1) 1 "only the tile reports readiness"
                    Expect.isFalse (copy.Contains "Enter / click to pick") "the roster footer owns selection guidance"
                    Expect.equal requests.Count 8 "one frame per tile"

                    Expect.equal
                        (requests |> Seq.filter (snd >> not) |> Seq.toList)
                        [ ("claude", false) ]
                        "only hovered tile is revealed"

                    Expect.isGreaterThanOrEqual (node 4).Width 20 "minimum tile width"
                    Expect.isGreaterThanOrEqual (node 4).Height 8 "minimum tile height"

                    if layout = SetupRosterView.Strip then
                        Expect.equal ((node 4).X, (node 4).Y) (4 * w / 9, 0) "center is fifth slice"
                    else
                        Expect.equal ((node 4).X, (node 4).Y) (w / 3, (node 3).Y) "center is second row, second column"
                        Expect.isGreaterThan (node 3).Y (node 0).Y "second row is below first"

                Expect.isFalse (copy.Contains "Auto-match") "only display, color and text-only controls remain"
                Expect.stringContains copy "Esc skip" "the entire exit hint fits"

                if w = 80 then
                    Expect.stringContains copy "Pairs with Anthropic" "pairing below the artwork"

                Expect.stringContains copy "pixel" "display follows resize"

        testCase "Wizard copy keeps credential handling in plain language"
        <| fun () ->
            let wizard = enter initial
            let credential = wizard |> step Msg.Advance

            let screen wizard =
                let frame = renderScenario palette ignore wizard 120 36 SetupWizardView.Compact None

                let buffer, _ = draw 120 36 (focusScenario wizard) frame
                [ for y in 0..35 -> buffer.RowText y ] |> String.concat " "

            for state in [ companionStep (); wizard; credential; apiModel initial ] do
                let copy = screen state

                for jargon in [ "0600"; "echoed" ] do
                    Expect.isFalse (copy.Contains jargon) "plain user-facing copy"

            Expect.stringContains (screen wizard) "Sign-in" "ChatGPT preset explains the action"
            Expect.stringContains (screen credential) "Hidden input" "masked field guidance"

        testCase "Viewport partition and rendering mode use the current terminal size"
        <| fun () ->
            for width, height, expected in
                [
                    120, 36, SetupWizardView.Landscape(60, 60)
                    160, 45, SetupWizardView.Landscape(80, 80)
                    80, 24, SetupWizardView.Landscape(54, 26)
                    60, 42, SetupWizardView.Portrait 21
                    60, 26, SetupWizardView.Portrait 10
                    80, 50, SetupWizardView.Portrait 25
                    90, 60, SetupWizardView.Portrait 30
                    100, 80, SetupWizardView.Portrait 40
                    50, 18, SetupWizardView.Compact
                    16, 8, SetupWizardView.Tiny
                ] do
                Expect.equal (SetupWizardView.layout width height true) expected "preview-aware layout"

            let provider =
                enter initial
                |> step (choose ProviderPresets.compatible)
                |> step (edit Field.Endpoint "https://example.test/v1")

            let palette = TerminalTheme.createForBackground None
            let key = SetupControls.key "Endpoint"

            for width, height in [ 120, 36; 80, 24; 60, 42; 50, 18 ] do
                let layout = SetupWizardView.layout width height true

                let frame =
                    renderScenario palette ignore provider width height layout (Some Ui.empty)

                let bounds =
                    {
                        X = 0
                        Y = 0
                        Width = width
                        Height = height
                    }

                let arranged = UiLayout.arrange UiViewState.Empty key frame bounds bounds

                let focused =
                    UiLayout.focusables (UiFocus.scopeOf arranged) "" |> UiFocus.target key

                Expect.isSome focused "the pre-resize editor key still resolves"

                match (UiLayout.tryFind (fun node -> node.Element.Key = key) arranged).Value.Element.Node with
                | Edit(spec, false) ->
                    Expect.equal spec.Editor.Text "https://example.test/v1" "stable editor state"
                    Expect.equal spec.Editor.Cursor spec.Editor.Length "stable cursor"
                | _ -> failtest "Expected Base URL editor"

            Expect.equal (SetupWizardView.layout 120 36 false) SetupWizardView.Compact "native canvas with no preview"

            let tiny = renderScenario palette ignore provider 14 6 SetupWizardView.Tiny None

            let bounds = { X = 0; Y = 0; Width = 14; Height = 6 }
            let tree = UiLayout.arrange UiViewState.Empty key tiny bounds bounds
            let bindings = ClientPanelScreenTestFixture.configured tree
            Expect.isNone (bindings.TryFind(KeyPress.Of Key.Enter)) "tiny mode holds the current step"
            Expect.isSome (bindings.TryFind(KeyPress.Of Key.Escape)) "Escape can always leave setup"

        testCase "The model summary distinguishes read-only fields from the bordered editor on short cards"
        <| fun () ->
            let model = apiModel initial
            let width, height = 50, 16
            let focus = SetupControls.key "ModelId"

            let narrow =
                (wizardScreen 38 height model).Split('\n')
                |> Array.find (fun row -> row.Contains "◆ Provider")

            Expect.stringContains narrow " · Key " "both fields remain visible when space is limited"
            Expect.stringContains narrow "…" "a long credential is abbreviated"

            for bg in [ Some(18uy, 20uy, 26uy); Some(250uy, 248uy, 245uy); None ] do
                let palette = TerminalTheme.createForBackground bg

                let render value =
                    let frame =
                        renderScenario
                            palette
                            ignore
                            (step (edit Field.ModelId value) model)
                            width
                            height
                            SetupWizardView.Compact
                            None

                    drawWithPalette palette width height focus frame

                for value in [ "small-model"; ""; String.replicate 100 "界" ] do
                    let buffer, tree = render value
                    let rows = Array.init height buffer.RowText
                    let summary = rows |> Array.findIndex (fun line -> line.Contains "◆ Provider")

                    let rule =
                        rows
                        |> Array.findIndex (fun line -> line.Contains "Save & launch")
                        |> fun action -> action - 1

                    Expect.equal (rule - summary) 1 "metadata fits on the row above the footer separator"
                    Expect.stringContains rows[rule + 2] "Esc" "the keybar remains inside the visible card"

                    let check start finish (text: string) foreground background dim =
                        let y =
                            [ start..finish ]
                            |> List.find (fun y -> rows[y].Contains(text, StringComparison.Ordinal))

                        let x = rows[y].IndexOf(text, StringComparison.Ordinal)
                        let style = buffer[x, y].Style

                        Expect.equal
                            (style.Foreground,
                             style.Background,
                             (style.Attributes &&& TextAttributes.Dim = TextAttributes.Dim))
                            (foreground, background, dim)
                            text

                    let input = (ClientPanelScreenTestFixture.find focus tree).Bounds
                    let surface = if bg.IsSome then palette.Surface else Color.Default
                    check input.Y input.Y "❯" palette.Accent surface false
                    check summary (rule - 1) "Provider" palette.Muted Color.Default (palette.Muted = Color.Default)
                    check summary (rule - 1) "anthropic" palette.Foreground Color.Default false
                    check summary (rule - 1) "Key" palette.Muted Color.Default (palette.Muted = Color.Default)

                    Expect.stringContains
                        rows[summary]
                        "◆ Provider anthropic · Key Private key file"
                        "provider and credential"

                    Expect.isFalse (rows[summary].Contains "Model") "the summary omits the model field"

                    if value = "" then
                        check input.Y input.Y "Type to filter or enter a custom ID" palette.Placeholder surface false

                        Expect.isTrue
                            (rows
                             |> Array.exists (fun line -> line.Contains ProviderPresets.anthropic.model.Value))
                            "at least 1 list row stays visible on short card"
                    elif value = "small-model" then
                        check input.Y input.Y value palette.Foreground surface false
                        Expect.isFalse (rows[summary].Contains value) "the model value stays out of the summary"

        testCase "The provider card hugs its controls and keeps both borders, the rail and the keybar on screen"
        <| fun () ->
            let wizard = enter initial

            for width, height, preview in
                [
                    120, 36, false
                    120, 36, true
                    160, 45, true
                    80, 24, true
                    60, 42, true
                    90, 60, true
                    50, 18, true
                    20, 10, false
                ] do
                let layout = SetupWizardView.layout width height preview
                let stage = if preview then Some Ui.empty else None

                let frame = renderScenario palette ignore wizard width height layout stage

                let buffer, tree = draw width height "setup:providers" frame
                let lines = Array.init height buffer.RowText

                let row (needle: string) =
                    lines |> Array.findIndex (fun line -> line.Contains needle)

                let top = row "╭"
                let bottom = lines |> Array.findIndexBack (fun line -> line.Contains '╯')
                let rail = lines[top + 1]

                for number in [ "✓ 1"; "◆ 2"; "○ 3"; "○ 4" ] do
                    Expect.stringContains rail number "complete one-row progress rail"

                Expect.stringContains lines[bottom - 1] "Esc" "one-row keybar inside the card"
                let left = lines[top].IndexOf '╭'
                let right = lines[bottom].IndexOf '╯'

                match layout with
                | SetupWizardView.Landscape(form, _) ->
                    let cardWidth = min 58 form
                    Expect.equal (right - left + 1) cardWidth "capped card width"
                    Expect.equal left ((form - cardWidth) / 2) "centered in left pane"
                    Expect.equal top ((height - (bottom - top + 1)) / 2) "vertically centered"
                | SetupWizardView.Portrait rows ->
                    let cardWidth = min 66 (width - 2)
                    let cardHeight = bottom - top + 1
                    Expect.equal (right - left + 1) cardWidth "capped card width"
                    Expect.equal left ((width - cardWidth) / 2) "centered below the avatar"
                    Expect.equal top (rows + (height - rows - cardHeight) / 2) "balanced in lower pane"
                | _ -> Expect.isLessThanOrEqual (abs (left - (width - right - 1))) 1 "horizontally centered"

                let scroll = ClientPanelScreenTestFixture.find "setup:body-2" tree

                if height >= 18 then
                    Expect.equal (scroll.Children.Head.Bounds.Height) scroll.Bounds.Height "body fits at natural height"
                    Expect.stringContains lines[top + 2] "▐ " "Galatea speaks above the choices"
                    let gap = row "Continue" - row "Custom provider name"
                    Expect.isGreaterThan gap 0 "content precedes action"
                    Expect.isLessThanOrEqual gap 6 "action stays close to the last control"

                    if height = 36 then
                        Expect.isGreaterThan top 0 "vertically centered"
                        Expect.isLessThan bottom (height - 1) "exterior space below card"
                else
                    Expect.isGreaterThan scroll.Children.Head.Bounds.Height scroll.Bounds.Height "overflow scrolls"


        testCase "Download progress paints the measured fill, track, percentage and byte totals"
        <| fun () ->
            let pending = companionStep () |> step Msg.Download

            let job =
                match pending.step with
                | Companion { activity = Downloading job } -> job
                | _ -> failtest "Expected download"

            let wizard =
                job.active
                |> Map.fold
                    (fun state id spec ->
                        step
                            (Msg.DownloadProgress(
                                id,
                                {
                                    DownloadedBytes = spec.Bytes / 2L
                                    TotalBytes = None
                                }
                            ))
                            state)
                    pending

            let frame = renderScenario palette ignore wizard 50 18 SetupWizardView.Compact None

            let buffer, _ = draw 50 18 "setup:cancel-download" frame
            let lines = Array.init 18 buffer.RowText
            let y = lines |> Array.findIndex (fun line -> line.Contains "24%")
            Expect.stringContains lines[y] "━━━░░░░░░░░░░░░░ 6.4 / 26.4 MiB · 24%" "bar and totals share one row"
            let x = lines[y].IndexOf '━'
            Expect.equal buffer[x, y].Style.Foreground palette.Accent "filled segment"
            Expect.equal buffer[x + 3, y].Style.Foreground palette.Hairline "remaining track"

            Expect.isTrue
                (lines |> Array.exists (fun line -> line.Contains "[Cancel download]"))
                "visible footer action"

            Expect.isFalse (lines |> Array.exists (fun line -> line.Contains "Esc to cancel")) "no duplicate hint"

        testCase "Initial unconfigured settings open once; project settings and explicit sessions suppress the wizard"
        <| fun () ->
            let start state snapshot =
                let pending, effects = apply ClientEvent.LoadConfiguration state

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Settings(id, SettingsRequest.Get _)) -> Some id
                        | _ -> None)

                apply (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(snapshot)))) pending
                |> fst

            let initialState =
                { ClientState.create (TestPaths.absolutePath "/project") "draft" with
                    setupAutoOpen = true
                }

            let opened = start initialState initial
            Expect.isSome opened.setup "first confirmed empty config opens setup"
            let skipped = opened |> send Msg.Escape
            Expect.isNone skipped.setup "Escape goes to landing"
            Expect.isNone (start skipped initial).setup "settings refresh cannot re-open setup"
            Expect.isSome (skipped |> act ClientAction.ComposerEnter).setup "explicit Enter can still open it"

            Expect.isNone
                (start
                    { initialState with
                        setupAutoOpen = false
                    }
                    initial)
                    .setup
                "explicit launch opts out"

            Expect.isNone (start initialState SettingsFixtures.defaults).setup "global defaults suppress setup"

            let project =
                { initial with
                    project =
                        Some
                            {
                                workdir = initialState.workdir
                                context_window = None
                                provider = "project"
                                model = "configured"
                                reasoning_effort = None
                            }
                }

            Expect.isNone (start initialState project).setup "workspace config suppresses setup"

        testCase "cancelling setup resolves the active draft's project"
        <| fun () ->
            let opened =
                ClientState.create "/project" "draft"
                |> chatSettings
                |> act ClientAction.OpenSetup

            let closed, effects = apply (ClientEvent.Setup Msg.Cancel) opened

            let id =
                effects
                |> List.pick (function
                    | ClientEffect.Send(Request.Settings(id, SettingsRequest.Get(Some "/project"))) -> Some id
                    | _ -> None)

            Expect.isNone closed.setup "the wizard has closed"
            Expect.isTrue closed.pending[id].current "the draft owns the project read"

        testCase "automatic setup waits for the new workdir after an unrelated settings reply"
        <| fun () ->
            let before = TestPaths.absolutePath "/before"
            let after = TestPaths.absolutePath "/after"

            let get directory =
                List.pick (function
                    | ClientEffect.Send(Request.Settings(id, SettingsRequest.Get target)) when target = directory ->
                        Some id
                    | _ -> None)

            let reply id settings =
                apply (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(settings))))
                >> fst

            let waiting, reads =
                { ClientState.create before "main" with
                    setupAutoOpen = true
                }
                |> apply ClientEvent.LoadConfiguration

            let config, globals =
                apply (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Settings)) waiting

            let picker, pathReads =
                apply (ClientEvent.Act(ClientAction.BrowseSetting(FormField.Session SettingField.Workdir))) config

            let read =
                pathReads
                |> List.pick (function
                    | ClientEffect.ReadPathPicker(id, _) -> Some id
                    | _ -> None)

            let moved, projectReads =
                apply (ClientEvent.PathPickerRead(read, Ok(PathPickerReadResult.Selected after))) picker

            let stillWaiting =
                moved
                |> reply (get (Some before) reads) initial
                |> reply (get None globals) initial

            Expect.isNone stillWaiting.setup "the global reply does not resolve the active project"
            Expect.isTrue stillWaiting.setupAutoOpen "automatic setup can still run once"
            Expect.isFalse (ClientState.modelUnconfigured stillWaiting) "a project read is outstanding"

            let project =
                { initial with
                    project =
                        Some
                            {
                                workdir = after
                                context_window = None
                                provider = "project"
                                model = "configured"
                                reasoning_effort = None
                            }
                }

            let finish settings =
                reply (get (Some after) projectReads) settings stillWaiting

            Expect.isNone (finish project).setup "the project binding suppresses setup"
            Expect.isSome (finish initial).setup "a confirmed empty project can open setup"

            let failed, _ =
                apply
                    (ClientEvent.Received(
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request(get (Some after) projectReads)
                                code = ProblemCode.Unavailable
                                text = "temporarily unavailable"
                            }
                    ))
                    stillWaiting

            Expect.isNone failed.setup "a failed read cannot confirm an empty project"
            Expect.isTrue failed.setupAutoOpen "a later successful read can still decide"
            Expect.isSome (act ClientAction.OpenSetup failed).setup "manual setup stays available"

            let disconnected, _ = apply (ClientEvent.Disconnected "lost") stillWaiting
            let reconnected, _ = apply ClientEvent.Reconnected disconnected
            Expect.isNone reconnected.setup "reconnect alone does not resolve the project"
            let loading, reads = apply ClientEvent.LoadConfiguration reconnected
            let retry, duplicate = apply ClientEvent.LoadConfiguration loading
            Expect.isEmpty duplicate "an explicit load reuses the active project read"

            Expect.isSome
                (reply (get (Some after) reads) initial retry).setup
                "a fresh project reply completes setup detection"

        testCase "Director reacts to setup activity and the starter prompt disappears on edit"
        <| fun () ->
            let initial = ClientState.create "/project" "draft"
            let waiting = initial |> act ClientAction.OpenSetup

            let pose now state =
                let input =
                    AvatarDirectorBridge.observe now (float now / 1000.) 0 0. 60. (DirectorInput.project state)

                AvatarDirector.step input AvatarDirector.initial |> fst

            Expect.equal (pose 1500L waiting).Pose PoseSlot.Ponder "loading settings"

            let failed =
                waiting
                |> PanelRouter.update (fun panel ->
                    { panel with
                        state =
                            PanelPage.Setup
                                { waiting.setup.Value with
                                    settings = LoadFailed "Unavailable"
                                    feedback = Some(Problem "Unavailable")
                                }
                    })

            let error = pose 1500L failed
            Expect.equal (error.Pose, error.Emote) (PoseSlot.Fluster, EmoteOverlay.Sweatdrop) "actionable error"
            let completed, _ = initial |> chatSettings |> modelSaved
            let workspace = send Msg.Escape completed
            let proud = pose 1500L workspace
            Expect.equal (proud.Pose, proud.Emote) (PoseSlot.Proud, EmoteOverlay.Sparkle) "completion reaction"
            Expect.notEqual (pose 5000L workspace).Pose PoseSlot.Proud "completion expires"
            Expect.isTrue (Composer.showsStarter workspace) "empty configured workspace offers a starter"
            let actions = ResizeArray<ClientAction>()
            let screen, tree = ClientPanelScreenTestFixture.frame 100 30 actions.Add workspace
            Expect.stringContains screen "@ files" "workspace shortcuts appear with the starter"

            match (ClientPanelScreenTestFixture.find "conversation:starter" tree).Element.Node with
            | Button button -> button.Activate()
            | _ -> failtest "Expected clickable starter"

            let action = Seq.exactlyOne actions
            let prompted, effects = apply (ClientEvent.Act action) workspace

            Expect.isFalse
                (effects
                 |> List.exists (function
                     | ClientEffect.Send(Request.Message _) -> true
                     | _ -> false))
                "starter only inserts a draft"

            Expect.equal (ClientState.composerEditor prompted).Text Composer.starterPrompt "starter is a draft"
            Expect.isFalse (Composer.showsStarter prompted) "typing dismisses starter"

            Expect.isFalse
                (Composer.showsStarter (workspace |> act ClientAction.OpenOmniPalette))
                "opening a panel dismisses starter"
    ]

let private terminalTests =
    [
        testCaseTask "Auto-setup queues early discovery and preserves footer focus while hovering"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                let pack = fixture.Load()
                use peer = new ClientConnectionFixture()
                use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                let terminal = TerminalInteractionTests.TestPresentation(120, 36)
                let scan = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let services =
                    { fixtureServices initial with
                        companionPacks =
                            fun () ->
                                scan.SetResult()
                                [ pack ], []
                    }

                let owner =
                    ClientRuntime.ClientRun(
                        terminal.Device,
                        (fun _ _ _ -> failtest "Unexpected copy"),
                        None,
                        "",
                        "draft",
                        peer.Connection,
                        stop.Token,
                        AvatarView.create,
                        setupServices = services,
                        autoSetup = true,
                        frameCommitted = terminal.CommitFrame
                    )

                let running = owner.Run(terminal.Attach, Seq.empty)

                let! settings = peer.ReadRequest(stop.Token)

                match settings with
                | Request.Settings(id, SettingsRequest.Get _) ->
                    do! peer.Notify(ServerFrame.Reply(id, HostReply.Settings(initial)), stop.Token)
                | unexpected -> failtestf "Expected configuration request, got %O" unexpected

                do! scan.Task.WaitAsync stop.Token

                let exercise () =
                    task {
                        let key local =
                            owner.State.panel.Value.ControlKey(SetupControls.key local)

                        let tile = key "tile-0"
                        let display = key "display"

                        let mouse code focusedKey =
                            terminal.WaitForFrame(
                                $"roster tile under pointer with {focusedKey} focused",
                                (fun frame ->
                                    frame.FocusedNode
                                    |> Option.filter (fun node -> node.MetricName = focusedKey)
                                    |> Option.bind (fun _ -> frame.ClickPoint tile)
                                    |> Option.map (fun (x, y) -> sprintf "\u001b[<%d;%d;%dM" code (x + 1) (y + 1))),
                                stop.Token
                            )

                        let! scroll = mouse 65 (key "tile-4")
                        terminal.Push(String.replicate 3 scroll)
                        do! terminal.WaitForFocusedMetric(key "tile-7", stop.Token)

                        terminal.Push "\t"
                        let! hover = mouse 35 display
                        terminal.Push hover

                        let! focused =
                            terminal.WaitForFrame(
                                "Claude hover preview",
                                (fun frame ->
                                    if frame.ScreenContains "◆ Claude" then
                                        Some frame.FocusedNode
                                    else
                                        None),
                                stop.Token
                            )

                        Expect.equal
                            (focused |> Option.map _.MetricName)
                            (Some display)
                            "passive preview keeps Tab focus"

                        terminal.Push "\u0003"
                        do! terminal.WaitForNoBounds(display, stop.Token)
                    }

                do!
                    Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                        task {
                            stop.Cancel()
                            do! running
                        })
            }

        testCaseTask "Attached /setup drag and double-click copies follow an in-flight main-client copy"
        <| fun () ->
            task {
                use peer = new ClientConnectionFixture()
                use stop = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                let terminal = TerminalInteractionTests.TestPresentation(90, 60)

                let copied = Collections.Concurrent.ConcurrentQueue<string>()

                let mainStarted =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let releaseMain =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let wizardStarted =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let owner =
                    ClientRuntime.ClientRun(
                        terminal.Device,
                        (fun _ text token ->
                            task {
                                if text = "main" then
                                    mainStarted.SetResult()
                                    do! releaseMain.Task.WaitAsync(token)
                                else
                                    wizardStarted.TrySetResult() |> ignore

                                copied.Enqueue text

                                return
                                    Ok(
                                        if text = "Art" then
                                            ClipboardDelivery.Terminal
                                        else
                                            ClipboardDelivery.Native
                                    )
                            }),
                        None,
                        "",
                        "draft",
                        peer.Connection,
                        stop.Token,
                        AvatarView.create,
                        setupServices = fixtureServices initial,
                        frameCommitted = terminal.CommitFrame
                    )

                let running = owner.Run(terminal.Attach, Seq.empty)
                terminal.App.Value.Post(fun () -> owner.Act(ClientAction.Copy "main"))

                let exercise () =
                    task {
                        do! mainStarted.Task.WaitAsync(stop.Token)
                        terminal.Push "/setup\r"

                        let point label receipt =
                            terminal.WaitForFrame(
                                $"wizard text {label} with {receipt}",
                                (fun frame ->
                                    if frame.ScreenContains receipt then
                                        frame.FindText label |> Option.map (fun (x, y) -> x + 1, y + 1)
                                    else
                                        None),
                                stop.Token
                            )

                        let mouse code ending (x, y) =
                            sprintf "\u001b[<%d;%d;%d%c" code x y ending

                        let! x, y = point "Art by ZipZipPipe" "Character companions"
                        terminal.Push(mouse 0 'M' (x, y) + mouse 32 'M' (x + 2, y) + mouse 0 'm' (x + 2, y))

                        while owner.State.setup.Value.copyAttempt.IsNone && not wizardStarted.Task.IsCompleted do
                            do! Task.Delay(10, stop.Token)

                        let! _ = Task.WhenAny(wizardStarted.Task, Task.Delay(150, stop.Token))
                        Expect.isFalse wizardStarted.Task.IsCompleted "the wizard waits for the main clipboard write"
                        releaseMain.SetResult()
                        let! author = point "ZipZipPipe" "✓ Sent to terminal clipboard."
                        let click = mouse 0 'M' author + mouse 0 'm' author
                        terminal.Push(click + click)

                        let! receipt =
                            terminal.WaitForFrame(
                                "wizard copy confirmation",
                                (fun frame ->
                                    if frame.ScreenContains "✓ Copied." then
                                        Some frame
                                    else
                                        None),
                                stop.Token
                            )

                        Expect.sequenceEqual
                            (copied.ToArray())
                            [ "main"; "Art"; "ZipZipPipe" ]
                            "one clipboard write per gesture"

                        Expect.isTrue
                            (receipt.ScreenContains "Character companions")
                            "the receipt appears in the wizard"
                    }

                do!
                    Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                        task {
                            stop.Cancel()
                            do! running
                        })
            }

        testCaseTask "Closing setup during a pin save preserves the next workspace display edit"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                use peer = new ClientConnectionFixture()
                use stop = new CancellationTokenSource(TimeSpan.FromSeconds 12.)

                let release =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let started =
                    TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                let path = Path.Combine(fixture.Root, "tui.json")
                let terminal = TerminalInteractionTests.TestPresentation(120, 36)
                let pack = fixture.Load()
                let local = SetupCommand.services fixture.Root true

                let services =
                    { fixtureServices initial with
                        companionPacks = fun () -> [ { pack with Id = "grok" }; { pack with Id = "claude" } ], []
                        saveCompanion =
                            fun baseline options ->
                                task {
                                    if options.Mode = CompanionMode.Character "claude" then
                                        started.SetResult()
                                        do! release.Task.WaitAsync(stop.Token)

                                    return! local.saveCompanion baseline options
                                }
                    }

                let owner =
                    ClientRuntime.ClientRun(
                        terminal.Device,
                        (fun _ _ _ -> failtest "Unexpected copy"),
                        Some path,
                        "",
                        "draft",
                        peer.Connection,
                        stop.Token,
                        AvatarView.create,
                        setupServices = services,
                        frameCommitted = terminal.CommitFrame
                    )

                let running = owner.Run(terminal.Attach, Seq.empty)
                let ui = terminal.App.Value
                ui.Post(fun () -> owner.Act ClientAction.OpenSetup)

                let exercise () =
                    task {
                        let! scope =
                            terminal.WaitForFrame(
                                "a focused Setup roster control",
                                (fun frame -> frame.FocusedNode |> Option.bind (_.MetricName >> PanelKeyScope.tryOwner)),
                                stop.Token
                            )

                        let key = { id = scope }.key << SetupControls.key

                        do! terminal.ClickControl(key "tile-6", stop.Token)
                        do! terminal.WaitForFocusedMetric(key "providers", stop.Token)
                        terminal.Push "\u001b[H\r"
                        do! started.Task.WaitAsync stop.Token

                        let! _ =
                            ui.PostAsync(
                                (fun () ->
                                    owner.Act ClientAction.DismissOrInterrupt

                                    owner.Act(
                                        ClientAction.StepSetting(FormField.Companion CompanionSettingField.Display, 1)
                                    )

                                    release.TrySetResult() |> ignore),
                                stop.Token
                            )

                        do! terminal.WaitFor("Companion settings saved", stop.Token)
                        let disk = ClientPreferences.load path |> Result.defaultWith failtest

                        Expect.equal
                            disk.companion.Mode
                            (CompanionMode.Character "claude")
                            "workspace edit keeps the queued pin"

                        Expect.notEqual
                            disk.companion.Display
                            CompanionOptions.defaults.Display
                            "workspace display edit persists"

                        Expect.equal owner.State.preferences disk "workspace commits the merged result"
                    }

                do!
                    Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                        task {
                            release.TrySetResult() |> ignore
                            stop.Cancel()
                            do! running
                        })
            }

        testCaseAsync "Ctrl+C cancels standalone setup in ordinary and Tiny layouts"
        <| async {
            for width, height, text in [ 50, 18, "Download 8 companions"; 18, 8, "Resize" ] do
                let! report =
                    interact width height (fixtureServices initial) ClientPreferences.defaults (fun device token ->
                        task {
                            do! waitFor device text token
                            device.Push "\u0003"
                        })

                Expect.isNone report "cancel returns without saving"
        }

        testCaseAsync "Clicking custom options focuses the framed name editor for immediate typing"
        <| async {
            let wizard = enter initial
            let expanded = step Msg.ToggleAdvanced wizard
            let focus = focusTransition (Some Msg.ToggleAdvanced) (Some wizard) expanded
            Expect.equal focus (Some "setup:Name") "the button hands focus to the new field"

            let frame =
                renderScenario palette ignore expanded 100 30 SetupWizardView.Compact None

            let buffer, _ = draw 100 30 focus.Value frame
            let lines = Array.init 30 buffer.RowText

            for title, tone in [ "Provider name", palette.SecondaryAccent; "Base URL", palette.Muted ] do
                let row = lines |> Array.findIndex (fun line -> line.Contains title)
                let x = lines[row].IndexOf '╭'
                Expect.equal buffer[x, row].Style.Foreground tone "border color follows editor focus"

            let! _ =
                interact 100 30 (fixtureServices initial) ClientPreferences.defaults (fun device token ->
                    task {
                        do! waitFor device "Download 8 companions" token
                        device.Push "\t\r"
                        let label = "[Custom provider name]"
                        do! waitFor device label token
                        let lines = device.Text.Split '\n'
                        let y = lines |> Array.findIndex (fun line -> line.Contains label)
                        let x = lines[y].IndexOf(label, StringComparison.Ordinal) + 2
                        device.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x (y + 1) x (y + 1))
                        do! waitFor device "Provider name" token
                        device.Push "-custom"
                        do! waitFor device "anthropic-custom" token
                        device.Push "\u0003"
                    })

            ()
        }

        testCaseAsync "Region click and focused keys switch the editable endpoint"
        <| async {
            for preset, international in
                [
                    ProviderPresets.qwen, "https://dashscope-intl.aliyuncs.com/compatible-mode/v1"
                    ProviderPresets.kimi, "https://api.moonshot.ai/v1"
                    ProviderPresets.glm, "https://api.z.ai/api/paas/v4"
                ] do
                let! _ =
                    interact 120 36 (fixtureServices initial) ClientPreferences.defaults (fun device token ->
                        task {
                            do! waitFor device "Download 8 companions" token
                            device.Push "\t\r"
                            do! waitFor device "❯ Anthropic" token
                            device.Push(String.replicate (List.findIndex ((=) preset) ProviderPresets.all) "\u001b[B")
                            let domestic = preset.baseUrl.Value

                            let expect region url =
                                task {
                                    do! waitFor device ("[Region ‹ " + region + " ›]") token
                                    do! waitFor device ("❯ " + url) token
                                }

                            do! expect "China" domestic
                            let lines = device.Text.Split '\n'
                            let y = Array.findIndex (fun (line: string) -> line.Contains "[Region") lines
                            let x = lines[y].IndexOf("[Region", StringComparison.Ordinal) + 2
                            let click = sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x (y + 1) x (y + 1)

                            for input in [ click; "\r"; " "; "\u001b[D"; "\u001b[C" ] do
                                device.Push input
                                do! expect "International" international
                                device.Push input
                                do! expect "China" domestic

                            device.Push "\u001b[Z\u0015https://proxy.test/v1"
                            do! expect "Custom" "https://proxy.test/v1"
                            device.Push "\t "
                            do! expect "International" international
                            device.Push "\u0003"
                        })

                ()
        }

        testCaseAsync "Single-line setup fields edit and traverse from the keyboard"
        <| async {
            let device = TestTerminalDevice(100, 30)
            let terminal = TerminalInteractionTests.TestPresentation(device)

            let! result =
                interactWith
                    device
                    terminal.Attachments
                    (fixtureServices initial)
                    ClientPreferences.defaults
                    (fun device token ->
                        task {
                            do! waitFor device "Download 8 companions" token
                            device.Push "\t\r"
                            do! waitFor device "❯ Anthropic" token
                            device.Push "\talpha beta"
                            do! waitFor device "❯ alpha beta" token
                            device.Push "\u0001X\u0005Y"
                            do! waitFor device "❯ Xalpha betaY" token
                            device.Push "\u0017Z"
                            do! waitFor device "❯ Xalpha Z" token
                            device.Push "\u001b[1;3D\u000bQ"
                            do! waitFor device "❯ Xalpha Q" token
                            device.Push "\u0015abc"
                            do! waitFor device "❯ abc" token
                            device.Push "\u0001\u0004\u001b[3~"
                            do! waitFor device "❯ c " token
                            device.Push "\u001f"
                            do! waitFor device "❯ bc " token
                            device.Push "\u001b[A\u001b[B"
                            do! waitFor device "❯ ChatGPT" token
                            let chatGptIndex = List.findIndex ((=) ProviderPresets.chatGpt) ProviderPresets.all
                            device.Push(String.replicate (ProviderPresets.all.Length - chatGptIndex - 1) "\u001b[B")
                            do! terminal.WaitFor("❯ OpenAI-Compatible", token)
                            device.Push "\t"
                            let! _ = waitFocus terminal token "setup:Endpoint"
                            Expect.isTrue (terminal.ScreenContains "❯ OpenAI-Compatible") "Tab preserves the provider"
                            device.Push "\t\t"
                            let! _ = waitFocus terminal token "setup:advance"
                            Expect.isTrue (terminal.ScreenContains "❯ OpenAI-Compatible") "Continue keeps the provider"
                            device.Push "\u001b[1;3D"
                            do! waitFor device "Download 8 companions" token
                            device.Push "\u0003"
                        })

            Expect.isNone result "left setup without saving"
        }

        testCaseAsync
            "Step 4 combobox clamps Down, cycles effort on empty Left/Right, edits cursor on non-empty Left/Right, and Tabs cleanly"
        <| async {
            let models =
                [
                    SettingsFixtures.availableModel
                        "alpha-pro"
                        "Alpha Pro"
                        (Some [ "low"; "medium"; "high" ])
                        (Some "medium")
                    SettingsFixtures.availableModel "beta-mini" "Beta Mini" (Some [ "low"; "high" ]) (Some "low")
                    SettingsFixtures.availableModel "gamma-lite" "Gamma Lite" (Some []) None
                ]

            let! saved =
                runOpenAiStep4Terminal models "Alpha Pro" (fun device terminal token ->
                    task {
                        // Empty query Left/Right cycles Reasoning effort.
                        do! terminal.WaitFor("Reasoning ‹ medium ›", token)
                        device.Push "\u001b[C"
                        do! terminal.WaitFor("Reasoning ‹ high ›", token)
                        device.Push "\u001b[D"
                        do! terminal.WaitFor("Reasoning ‹ medium ›", token)

                        // Repeated Down clamps at the last model without escaping to Reasoning or Save.
                        device.Push(String.replicate 10 "\u001b[B")
                        do! terminal.WaitFor("❯ gpt-6.2-astra", token)
                        device.Push "\u001b[B\u001b[B\u001b[A"
                        do! terminal.WaitFor("❯ Gamma Lite", token)

                        Expect.equal
                            (terminal.FocusedNode |> Option.map _.MetricName)
                            (Some "setup:ModelId")
                            "Down never escapes setup:ModelId"

                        // Move back up to Beta Mini and verify Tab order skips model list and preserves selection.
                        device.Push "\u001b[A"
                        do! terminal.WaitFor("❯ Beta Mini", token)
                        do! terminal.WaitFor("Reasoning ‹ low ›", token)
                        device.Push "\t"
                        let! _ = waitFocus terminal token "setup:reasoning"
                        Expect.isTrue (terminal.ScreenContains "❯ Beta Mini") "Tab preserves selected model"

                        device.Push "\t"
                        let! _ = waitFocus terminal token "setup:advance"
                        Expect.isTrue (terminal.ScreenContains "❯ Beta Mini") "Tab preserves selected model"

                        device.Push "\t"
                        let! _ = waitFocus terminal token "setup:back"

                        device.Push "\t"
                        let! _ = waitFocus terminal token "setup:ModelId"

                        // Non-empty query on a reasoning-capable model: Left/Right moves cursor instead of cycling effort.
                        device.Push "be"
                        do! terminal.WaitFor("❯ be", token)

                        Expect.isTrue
                            (terminal.ScreenContains "Reasoning ‹ low ›")
                            "matching query keeps reasoning support active"

                        device.Push "\u001b[D\u001b[Ct"
                        do! terminal.WaitFor("❯ bet", token)

                        Expect.isTrue
                            (terminal.ScreenContains "Reasoning ‹ low ›")
                            "Left and Right on non-empty query move caret without cycling effort"

                        device.Push "\u001b[DX"
                        do! terminal.WaitFor("❯ beXt", token)

                        // First Esc clears filter and keeps catalog models; second Esc returns to Step 3.
                        device.Push "\u001b"
                        do! terminal.WaitFor("❯ Alpha Pro", token)
                        device.Push "\u001b"
                        do! terminal.WaitFor("Paste API key", token)

                        // Re-enter Step 4, filter for Beta, pick Reasoning high via empty Right, and save via Ctrl+S.
                        device.Push "\r"
                        do! terminal.WaitFor("❯ Alpha Pro", token)
                        device.Push "beta"
                        do! terminal.WaitFor("❯ Beta Mini", token)
                        device.Push "\u001b"
                        do! terminal.WaitFor("Alpha Pro", token)

                        Expect.isTrue (terminal.ScreenContains "❯ Beta Mini") "Esc preserves selected catalog model"

                        device.Push "\u001b[C"
                        do! terminal.WaitFor("Reasoning ‹ high ›", token)
                        device.Push "\t\u0013"
                    })

            Expect.sequenceEqual saved [ "beta-mini", Some "high" ] "saved filtered selection and effort via Ctrl+S"

            let! saved =
                runOpenAiStep4Terminal models "Alpha Pro" (fun device terminal token ->
                    task {
                        device.Push "manual-model"
                        do! terminal.WaitFor("Use custom ID: manual-model", token)
                        device.Push "\r"
                    })

            Expect.sequenceEqual
                (saved |> Seq.map fst)
                [ "manual-model" ]
                "Enter saves an immediately filtered custom ID"
        }

        testCaseAsync
            "Step 4 clicking or wheeling the non-focusable model list selects the row and focuses setup:ModelId"
        <| async {
            let models =
                [
                    for slug, label in [ "alpha-1", "Alpha One"; "beta-2", "Beta Two"; "gamma-3", "Gamma Three" ] ->
                        SettingsFixtures.availableModel slug label None None
                ]

            let! saved =
                runOpenAiStep4Terminal models "Alpha One" (fun device terminal token ->
                    task {
                        // Tab away to Save & finish, then click Beta Two in the non-focusable model list.
                        device.Push "\t"
                        let! _ = waitFocus terminal token "setup:advance"

                        do! terminal.ClickText("Beta Two", token)
                        do! terminal.WaitFor("❯ Beta Two", token)
                        let! _ = waitFocus terminal token "setup:ModelId"

                        // Wheel down over the model list advances selection.
                        let! wheelDown =
                            terminal.WaitForFrame(
                                "wheel target on Beta Two",
                                (fun frame ->
                                    frame.FindText "Beta Two"
                                    |> Option.map (fun (x, y) -> sprintf "\u001b[<65;%d;%dM" (x + 1) (y + 1))),
                                token
                            )

                        device.Push wheelDown
                        do! terminal.WaitFor("❯ gpt-6.2-astra", token)

                        // Click Gamma Three while already focused on setup:ModelId, then Enter saves it.
                        do! terminal.ClickText("Gamma Three", token)
                        do! terminal.WaitFor("❯ Gamma Three", token)

                        Expect.equal
                            (terminal.FocusedNode |> Option.map _.MetricName)
                            (Some "setup:ModelId")
                            "focus stays on setup:ModelId"

                        device.Push "\r"
                    })

            Expect.sequenceEqual (List.map fst saved) [ "gamma-3" ] "Enter saves the clicked model"
        }

        testCaseAsync "Live resize preserves masked editor text, caret and stage draft"
        <| async {
            use fixture = new CompanionPackFixture.PackFixture()
            let whale = fixture.Load()

            let captured =
                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

            let preferences =
                { ClientPreferences.defaults with
                    companion =
                        { CompanionOptions.defaults with
                            Display = CellDisplay.Pixel
                        }
                }

            let services =
                { fixtureServices initial with
                    companionPacks = fun () -> [ whale ], []
                    writeKey =
                        fun _ secret ->
                            captured.SetResult secret
                            Ok "/keys/deepseek.key"
                }

            let device = TestTerminalDevice(120, 36)

            let! result =
                interactWith device (ignore, ignore) services preferences (fun device token ->
                    task {
                        do! waitFor device "Other / Custom" token
                        device.Push "\u001b[A\r"
                        do! waitFor device "STARTER PRESETS" token
                        device.Push "\r"
                        do! waitFor device "Paste API key" token
                        device.Push "ab SECRET\u0017\u0005\u007f\u001f\u0007\u001b[D"
                        do! waitFor device "••" token

                        for columns, rows in [ 80, 24; 60, 42; 50, 18; 14, 6; 120, 36 ] do
                            device.Resize(columns, rows)
                            do! waitFor device (if columns < 20 then "Resize" else "◆ 3 Key") token

                        device.Push "X\r"
                        do! waitFor device "deepseek-flash" token
                        device.Push "\r"
                    })

            Expect.isSome result "model saved after resizing"
            Expect.isTrue captured.Task.IsCompletedSuccessfully "secret captured before wizard exit"
            let secret = captured.Task.Result
            Expect.equal secret "aXb" "same editor and cursor after live resize"
            Expect.isFalse (device.Output.Contains secret) "secret is absent from all terminal output"
        }
        testCaseAsync "Saved provider and starter headers are skipped going down and up"
        <| async {
            let! _ =
                interact
                    100
                    30
                    (fixtureServices SettingsFixtures.defaults)
                    ClientPreferences.defaults
                    (fun device token ->
                        task {
                            do! waitFor device "Download 8 companions" token
                            device.Push "\t\r"
                            do! waitFor device "SAVED PROVIDERS" token
                            do! waitFor device "STARTER PRESETS" token
                            do! waitFor device "❯ openai" token
                            device.Push "\u001b[B"
                            do! waitFor device "❯ Anthropic" token
                            device.Push "\u001b[A"
                            do! waitFor device "❯ openai" token
                            device.Push "\r"
                            do! waitFor device "Environment · OPENAI_API_KEY" token
                            device.Push "\u0003"
                        })

            ()
        }

        testCaseTask "The live companion stage and nameplate follow resized card geometry"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                let pack = fixture.Load()
                let start = startScenario true ClientPreferences.defaults (Some initial) |> fst
                let partial = step (Msg.PacksDiscovered(start.packScan.Value, [ pack ], [])) start

                let options =
                    { CompanionOptions.defaults with
                        Mode = CompanionMode.Character pack.Id
                        Display = CellDisplay.Braille
                    }

                let wizard =
                    skipCharacter partial
                    |> updatePreferences (fun preferences -> { preferences with companion = options })

                let snapshot =
                    { ClientState.create "" "setup" with
                        companionPacks = wizard.data.packs
                    }
                    |> PanelRouter.openPanel (PanelPage.Setup wizard.model)

                use companion = new CompanionView(ignore)
                let director = AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)

                for width, height in [ 120, 36; 80, 24; 60, 42; 50, 18 ] do
                    let view () =
                        prepareWizardFrame director width height palette companion true ignore snapshot wizard

                    view () |> ignore
                    do! companion.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 3.)
                    companion.BeforeFrame() |> ignore
                    let buffer, tree = draw width height "setup:companions" (view ())
                    let lines = Array.init height buffer.RowText
                    let layout = SetupWizardView.layout width height true

                    match SetupWizardView.viewport width height layout with
                    | Some(stageWidth, stageHeight) ->
                        let plate = lines[stageHeight - 1].Substring(width - stageWidth)
                        Expect.stringContains plate " ◇ Whale " "the full name fits the stage"

                        Expect.isTrue
                            (lines[0 .. stageHeight - 2]
                             |> Array.exists (fun line ->
                                 line.Substring(width - stageWidth) |> Seq.exists (fun c -> c >= '⠀' && c <= '⣿')))
                            "live encoded stage pixels"
                    | None ->
                        Expect.isFalse
                            (lines |> Array.exists (fun line -> line.Contains "◇ Whale"))
                            "compact has no stage"

                    for key in [ "providers"; "advance"; "back" ] do
                        let node = ClientPanelScreenTestFixture.find (SetupControls.key key) tree
                        Expect.isGreaterThan node.Clip.Height 0 "controls remain visible after resize"
            }

        testCaseTask "An unreported terminal background uses identical setup and workspace stage colors"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                use stop = new CancellationTokenSource()
                let device = TestTerminalDevice(80, 24)

                let stage =
                    StageController.Stage(
                        device,
                        None,
                        ignore,
                        (fun f -> task { f () }),
                        ignore,
                        AvatarView.create,
                        None,
                        stop.Token
                    )

                let exercise () =
                    task {
                        let pack = fixture.Load()

                        let wizard =
                            pickCompanion pack initial (Msg.SelectCompanion CompanionMode.Auto)
                            |> withPacks [ pack ]

                        let workspace = attachWizard wizard (ClientState.create "" "setup")
                        let workspace = PanelRouter.pop workspace

                        let workspace =
                            { workspace with
                                interaction =
                                    { workspace.interaction with
                                        avatar = Some(AvatarInteraction.initial)
                                    }
                            }

                        let current, _ =
                            let setup = attachWizard wizard workspace
                            stage.BeforeFrame(setup, DirectorInput.project setup) |> ignore
                            stage.PrepareSetup(ignore, setup.panel.Value.keyScope, setup, wizard.model)

                        stage.BeforeFrame(workspace, DirectorInput.project workspace) |> ignore
                        let workspacePalette, _, _, _, _ = stage.PrepareFrame workspace

                        Expect.equal
                            (TerminalTheme.stageColors current)
                            (TerminalTheme.stageColors TerminalTheme.avatarPalette)
                            "fallback stage colors"

                        Expect.equal current.Surface Color.Default "avatar backdrop preserves the native input well"

                        Expect.equal
                            (TerminalTheme.stageColors current)
                            (TerminalTheme.stageColors workspacePalette)
                            "workspace handoff"

                        let caps =
                            { TerminalCapabilities.Unknown with
                                Output =
                                    { TerminalCapabilities.Unknown.Output with
                                        ColorDepth = Palette16
                                    }
                            }

                        stage.ConfigureTerminal caps

                        let setup16, _ =
                            let setup = attachWizard wizard workspace
                            stage.BeforeFrame(setup, DirectorInput.project setup) |> ignore
                            stage.PrepareSetup(ignore, setup.panel.Value.keyScope, setup, wizard.model)

                        stage.BeforeFrame(workspace, DirectorInput.project workspace) |> ignore
                        let workspace16, _, _, _, _ = stage.PrepareFrame workspace
                        let ansi = TerminalTheme.createForCapabilities caps

                        for displayed in [ setup16; workspace16 ] do
                            Expect.equal
                                displayed
                                { ansi with
                                    RecessedWell = current.RecessedWell
                                    Scrim = current.Scrim
                                }
                                "avatar fallback keeps ANSI controls and stage colors"
                    }

                do!
                    Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                        task {
                            stop.Cancel()
                            do! stage.StopCompanion()
                            do! stage.Completion
                        })
            }

        for width, height, validWarm, auto in
            [
                100, 30, true, true
                100, 30, true, false
                50, 18, true, false
                100, 30, false, false
                60, 42, false, false
            ] do
            testCaseTask
                $"First workspace frame at %d{width}x%d{height} with matching prewarm %b{validWarm} and auto %b{auto}"
            <| fun () ->
                task {
                    use fixture = new CompanionPackFixture.PackFixture()
                    let fixturePack = fixture.Load()

                    let settings, model, pack, packs =
                        if auto then
                            let provider =
                                SettingsFixtures.changeProvider
                                    SettingsFixtures.defaults.config.providers.Value["openai"]
                                    (Some ProviderKind.Anthropic)
                                    None
                                    None
                                    None
                                    None

                            let settings =
                                { initial with
                                    config =
                                        { initial.config with
                                            providers = Some(Map.ofList [ "work", provider ])
                                        }
                                }

                            let model =
                                pickCharacter fixturePack settings 4
                                |> step (Msg.SelectProvider(ProviderChoice.Existing "work"))
                                |> step Msg.Advance
                                |> step Msg.Advance
                                |> step (edit Field.ModelId "internal-model")

                            settings, model, (model.packs |> List.find (fun pack -> pack.Id = "claude")), model.packs
                        else
                            SettingsFixtures.defaults, apiModel initial, fixturePack, [ fixturePack ]

                    let options =
                        { CompanionOptions.defaults with
                            Mode =
                                if auto then
                                    CompanionMode.Auto
                                else
                                    CompanionMode.Character pack.Id
                            Display = CellDisplay.Braille
                        }

                    let wizard =
                        model
                        |> withPacks packs
                        |> updatePreferences (fun preferences -> { preferences with companion = options })

                    let snapshot =
                        { ClientState.create "" "setup" with
                            companionPacks = wizard.data.packs
                            preferences = wizard.preferences
                        }
                        |> PanelRouter.openPanel (PanelPage.Setup wizard.model)

                    use gate = new ManualResetEventSlim(false)
                    let mutable launched = false

                    let render request =
                        if Volatile.Read(&launched) then
                            gate.Wait(TimeSpan.FromSeconds 5.) |> ignore

                        use tileRenderer = new CompanionRenderer()
                        tileRenderer.Render request

                    use companion = new CompanionView(ignore, renderFrame = render)
                    let director = AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)

                    prepareWizardFrame director width height palette companion true ignore snapshot wizard
                    |> ignore

                    let warm =
                        { companion.GalleryRequest(width, height, options, pack, false, palette) with
                            FitCanvas = false
                        }

                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                    do! companion.WaitForRenderAsync().WaitAsync(timeout.Token)
                    companion.BeforeFrame() |> ignore

                    let requests =
                        if validWarm then
                            [ warm ]
                        else
                            [
                                { warm with FitCanvas = true }
                                { warm with Silhouette = true }
                                { warm with
                                    EmotesEnabled = not options.Emotes
                                }
                                { warm with
                                    BackdropColor = struct (255uy, 255uy, 255uy)
                                }
                                { warm with
                                    ForegroundColor = struct (0uy, 0uy, 0uy)
                                }
                            ]

                    if not validWarm then
                        companion.RequestGallery requests

                    for request in requests do
                        while (companion.GalleryFrame request).IsNone do
                            do! Task.Delay(5, timeout.Token)
                            companion.BeforeFrame() |> ignore

                    Expect.equal
                        (warm.Pose, warm.FaceKey, warm.Emote)
                        (PoseSlot.Proud, "cheerful_open", EmoteOverlay.Sparkle)
                        "warm awakening"

                    let image = companion.GalleryFrame warm
                    let pending, id, _ = save wizard

                    let workspace, _ =
                        apply (ClientEvent.Setup(Msg.Saved(id, Ok settings, None))) (attachWizard pending snapshot)

                    Expect.isNone workspace.setup "lands immediately"
                    Expect.equal workspace.focusOrigin.region FocusRegion.Composer "composer focused"
                    let interaction = workspace.interaction.avatar.Value

                    Expect.equal
                        (DirectorInput.resolveCompanion workspace |> Option.map _.Id)
                        (Some pack.Id)
                        "launch resolves the prewarmed character"

                    Volatile.Write(&launched, true)

                    try
                        companion.Publish(
                            width,
                            height,
                            workspace.preferences.companion,
                            DirectorInput.resolveCompanion workspace,
                            palette,
                            false,
                            director.Publish(DirectorInput.project workspace)
                        )

                        let backdrop =
                            companion.RenderBackdrop(width, height, interaction, ignore, ignore, palette)
                            |> Option.get

                        let buffer, _ = draw width height "" backdrop

                        let expectedRows =
                            match image with
                            | Some frame ->
                                let expected, _ =
                                    draw
                                        width
                                        height
                                        ""
                                        (Ui.canvas
                                            {
                                                Measure = (fun _ -> height)
                                                Focusable = false
                                                Draw = (fun p -> frame.Draw p)
                                            })

                                Array.init height expected.RowText
                            | None -> Array.create height (String.replicate width " ")

                        let actual = Array.init height buffer.RowText

                        Expect.equal
                            actual
                            expectedRows
                            "only compatible full-screen frames paint before the live worker returns"

                        Expect.equal
                            (actual |> Array.exists (fun row -> row.Trim() <> ""))
                            validWarm
                            "sprite visibility"
                    finally
                        gate.Set()
                }

        testCaseTask "Auto and pinned characters keep the provider card in place when a preview is unavailable"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                let healthy = fixture.Load()

                let broken =
                    { healthy with
                        Id = "gemini"
                        ModelMatch = [ "gemini" ]
                    }

                let start = enter initial

                let wizard =
                    step (Msg.PacksDiscovered(start.packScan.Value, [ healthy; broken ], [])) start

                return!
                    withFailingPreview broken.Id (fun companion prepare snapshot ->
                        task {
                            let view width height drawing mode preset =
                                let state = step (choose preset) wizard

                                let state =
                                    state
                                    |> updatePreferences (fun preferences ->
                                        { preferences with
                                            companion =
                                                { preferences.companion with
                                                    Mode = mode
                                                }
                                        })

                                prepare width height palette companion drawing ignore snapshot state

                            view 100 30 true CompanionMode.Auto ProviderPresets.gemini |> ignore
                            do! companion.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 3.)
                            companion.BeforeFrame() |> ignore

                            for width, height in [ 100, 30; 60, 42 ] do
                                for drawing in [ true; false ] do
                                    let bounds mode preset expectStage =
                                        let buffer, tree =
                                            view width height drawing mode preset
                                            |> draw width height "setup:providers"

                                        let screen = Array.init height buffer.RowText |> String.concat "\n"

                                        Expect.equal
                                            (screen.Contains healthy.DisplayName)
                                            expectStage
                                            "nameplate follows preview availability"

                                        setupCardBounds tree

                                    for mode in [ CompanionMode.Auto; CompanionMode.Character healthy.Id ] do
                                        let staged = bounds mode ProviderPresets.deepSeek true

                                        Expect.equal
                                            (bounds mode ProviderPresets.gemini false)
                                            staged
                                            "card X, Y, width and height stay fixed"
                        })
            }

        testCaseTask "Step 4 keeps its companion pane when the selected gateway model has no renderable preview"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                let fallback = fixture.Load()

                let matched =
                    { fallback with
                        Id = "gemini"
                        DisplayName = "Matched companion"
                        ModelMatch = [ "gemini" ]
                    }

                let wizard =
                    enter initial
                    |> step (choose ProviderPresets.compatible)
                    |> step (edit Field.Endpoint "https://team.test/api/v1")
                    |> step Msg.Advance
                    |> step (edit Field.Key "fixture")
                    |> step Msg.Advance
                    |> completeModelDiscovery [ "gemini-pro"; "other-model" ]
                    |> withPacks [ fallback; matched ]
                    |> updatePreferences (fun preferences ->
                        { preferences with
                            companion =
                                { preferences.companion with
                                    Mode = CompanionMode.Auto
                                    Display = CellDisplay.Braille
                                }
                        })

                let unmatched = step (Msg.MoveModel 1) wizard
                let custom = step (edit Field.ModelId "private-id") unmatched
                Expect.equal (previewId wizard) (Some matched.Id) "the first model matches a pack"
                Expect.equal (previewId unmatched) (Some fallback.Id) "the second model uses the fallback pack"
                Expect.equal (previewId custom) (Some fallback.Id) "the custom model uses the fallback pack"

                return!
                    withFailingPreview fallback.Id (fun companion prepare snapshot ->
                        task {
                            prepare 120 36 palette companion true ignore snapshot unmatched |> ignore

                            do! companion.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 3.)
                            companion.BeforeFrame() |> ignore

                            Expect.isFalse
                                (companion.IsHealthy fallback)
                                "the unmatched models have no available preview"

                            for width, height in [ 120, 36; 60, 42 ] do
                                let view expectNameplate wizard =
                                    let buffer, tree =
                                        SetupWizardRunner.view
                                            id
                                            width
                                            height
                                            palette
                                            companion
                                            ignore
                                            wizard.data
                                            wizard.model
                                        |> draw width height "setup:ModelId"

                                    let screen = Array.init height buffer.RowText |> String.concat "\n"

                                    Expect.equal
                                        (screen.Contains matched.DisplayName)
                                        expectNameplate
                                        "nameplate visibility"

                                    modelCardBounds tree

                                let staged = view true wizard

                                Expect.equal
                                    (view false unmatched)
                                    staged
                                    "unmatched model keeps the card and input bounds"

                                Expect.equal (view false custom) staged "custom model keeps the card and input bounds"
                        })
            }

        testCaseTask "input and frame use the same control bounds after a preview fails"
        <| fun () ->
            task {
                use fixture = new CompanionPackFixture.PackFixture()
                let pack = fixture.Load()

                let wizard =
                    pickCompanion pack initial (Msg.SelectCompanion CompanionMode.Auto)
                    |> withPacks [ pack ]

                let snapshot =
                    { ClientState.create "" "setup" with
                        companionPacks = wizard.data.packs
                    }
                    |> PanelRouter.openPanel (PanelPage.Setup wizard.model)

                let palette = TerminalTheme.createForBackground None
                let key = SetupControls.key "providers"

                use companion =
                    new CompanionView(ignore, renderFrame = (fun _ -> raise (IOException "missing asset")))

                let director = AvatarDirectorRunner(AvatarDirector.defaultSleepSeconds)

                let bounds =
                    {
                        X = 0
                        Y = 0
                        Width = 100
                        Height = 30
                    }

                let controls drawing =
                    let screen =
                        prepareWizardFrame director 100 30 palette companion drawing ignore snapshot wizard

                    let tree = UiLayout.arrange UiViewState.Empty key screen bounds bounds
                    (ClientPanelScreenTestFixture.find key tree).Bounds

                let preview = controls false
                controls true |> ignore
                do! companion.WaitForRenderAsync().WaitAsync(TimeSpan.FromSeconds 3.)
                companion.BeforeFrame() |> ignore
                let drawn = controls true
                Expect.equal (controls false) drawn "input and drawing both fall back to the full form"
                Expect.isGreaterThan drawn.Width preview.Width "failed stage releases its width"
            }
        testCaseAsync "version conflict discards the unique pending key and preserves live credentials"
        <| async {
            use fixture = new CompanionPackFixture.PackFixture()
            let directory = fixture.Root
            let services = SetupCommand.services directory false

            let old =
                services.writeKey "anthropic" "active-secret" |> Result.defaultWith failtest

            let keyDirectory = Path.GetDirectoryName old |> nonNull
            let mutable pending = ""

            let services =
                { services with
                    settings = fun _ -> Task.FromResult(Ok initial)
                    writeKey =
                        fun name secret ->
                            let result = services.writeKey name secret
                            result |> Result.iter (fun path -> pending <- path)
                            result
                    save =
                        fun version sections token ->
                            let original = SettingsFixtures.defaults.config.providers.Value["openai"]

                            let current =
                                SettingsFixtures.changeProvider
                                    original
                                    (Some ProviderKind.Anthropic)
                                    None
                                    (Some None)
                                    (Some(Some old))
                                    None

                            let config =
                                { initial.config with
                                    providers = Some(Map.ofList [ "anthropic", current ])
                                }

                            File.WriteAllText(Config.configurationPath directory, TestJson.text config)
                            services.save version sections token
                }

            let! _ =
                interact 100 30 services ClientPreferences.defaults (fun device token ->
                    task {
                        do! waitFor device "Download 8 companions" token
                        device.Push "\t\r"
                        do! waitFor device "OpenAI-Compatible" token
                        device.Push "\r"
                        do! waitFor device "Paste API key" token
                        device.Push "replacement\r"
                        do! waitFor device "Save & finish" token
                        device.Push "\r"
                        do! waitFor device "Configuration changed" token
                        device.Push "\u0003"
                    })

            Expect.notEqual pending old "replacement received a new path"
            Expect.equal (ApiKeyStore.read old) (Ok "active-secret") "active key never changed"
            Expect.equal (Directory.GetFiles keyDirectory) [| old |] "refused key was removed"
        }
        testCaseAsync "lost save reply retains the pending file and rereads settings before retry"
        <| async {
            use fixture = new CompanionPackFixture.PackFixture()
            let local = SetupCommand.services fixture.Root false
            let mutable pending = ""
            let mutable reads = 0

            let services =
                { fixtureServices initial with
                    settings =
                        fun _ ->
                            reads <- reads + 1
                            Task.FromResult(Ok initial)
                    writeKey =
                        fun provider secret ->
                            let path = local.writeKey provider secret |> Result.defaultWith failtest
                            pending <- path
                            Ok path
                    save = fun _ _ _ -> Task.FromException<_>(IOException "lost reply")
                }

            let! _ =
                interact 100 30 services ClientPreferences.defaults (fun device token ->
                    task {
                        do! waitFor device "Download 8 companions" token
                        device.Push "\t\r"
                        do! waitFor device "OpenAI-Compatible" token
                        device.Push "\r"
                        do! waitFor device "Paste API key" token
                        device.Push "possibly-committed\r"
                        do! waitFor device "Save & finish" token
                        device.Push "\r"
                        do! waitFor device "Save outcome unknown" token
                        do! waitFor device "Continue" token
                        device.Push "\u0003"
                    })

            Expect.equal reads 2 "initial and recovery reads"

            Expect.equal
                (ApiKeyStore.read pending)
                (Ok "possibly-committed")
                "a committed config can still read its key"
        }
        for columns, rows, remote in [ 120, 36, false; 80, 24, true; 42, 15, true; 42, 14, true ] do
            testCaseAsync $"Step 3 copies and scrolls the sign-in prompt at %d{columns}×%d{rows}"
            <| async {
                let url = "http://127.0.0.1:54321/continue/" + String.replicate 33 "a" + "final"

                let ssh =
                    "ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:54321:127.0.0.1:54321 user@server"

                let mutable loginToken = CancellationToken.None

                let services =
                    { fixtureServices initial with
                        chatGptStatus = fun _ -> registration LocalState.SignedOut
                        chatGptLogin =
                            fun show _ _ _ token ->
                                task {
                                    loginToken <- token

                                    show
                                        {
                                            url = url
                                            sshCommand = (if remote then Some ssh else None)
                                            browserOpened = not remote
                                        }

                                    do! Task.Delay(Timeout.Infinite, token)
                                    return LoginOutcome.Failed "Unexpected completion"
                                }
                    }

                let device = TestTerminalDevice(columns, rows)
                device.Environment <- device.Environment.Add("SSH_TTY", "/dev/pts/1")
                let terminal = TerminalInteractionTests.TestPresentation(device)

                let! _ =
                    interactWith device terminal.Attachments services ClientPreferences.defaults (fun device token ->
                        task {
                            let waitForText text = terminal.WaitFor(text, token)

                            let mouse code ending (x, y) =
                                sprintf "\u001b[<%d;%d;%d%c" code (x + 1) (y + 1) ending

                            let click point = mouse 0 'M' point + mouse 0 'm' point

                            let doubleClick label (frame: TerminalInteractionTests.TestFrame) =
                                frame.FindText label |> Option.map (fun point -> click point + click point)

                            let drag startLabel endLabel (frame: TerminalInteractionTests.TestFrame) =
                                (frame.FindText startLabel, frame.FindText endLabel)
                                ||> Option.map2 (fun start (x, y) ->
                                    let endpoint = x + TextWidth.measure endLabel - 1, y
                                    mouse 0 'M' start + mouse 32 'M' endpoint + mouse 0 'm' endpoint)

                            let copied (value: string) gesture =
                                task {
                                    let! input = terminal.WaitForFrame($"copy target for {value}", gesture, token)
                                    let payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes value)
                                    let start = device.Output.Length
                                    device.Push input

                                    while device.Output.IndexOf(
                                            ("\u001b]52;c;" + payload + "\u0007"),
                                            start,
                                            StringComparison.Ordinal
                                        )
                                            <
                                            0 do
                                        do! Task.Delay(10, token)

                                    do! waitForText "✓ Sent to terminal clipboard."
                                }

                            do! waitForText "Download 8 companions"
                            device.Push "\t\r"
                            do! waitForText "ChatGPT"
                            device.Push "\u001b[B\r"
                            do! waitForText "[Sign in with ChatGPT]"
                            device.Push "\r"

                            do!
                                waitForText (
                                    if remote then
                                        "Waiting for sign-in"
                                    else
                                        "Waiting for browser"
                                )

                            do! waitForText "[Cancel sign-in]"
                            Expect.isFalse (terminal.ScreenContains "[Copy") "only sign-in cancellation is offered"

                            if rows = 15 then
                                do! waitForText "http://"
                                Expect.isFalse (terminal.ScreenContains "final") "only the start of the URL fits"
                                do! copied url (doubleClick "http://")
                                do! copied "http" (drag "http://" "http")
                            elif rows = 14 then
                                do! waitForText "2. Sign-in link"
                                Expect.isFalse (terminal.ScreenContains "http://") "the URL starts below the viewport"
                                device.Push "\t\u001b[B"
                                do! waitForText "http://"
                                device.Push "\u001b[A"
                                do! waitForText "Forward the port"
                                device.Push "\u001b[6~"
                                do! waitForText "final"
                                do! waitForText "Expires in 5 minutes."
                                device.Push "\u001b[5~"
                                do! waitForText "Forward the port"
                            elif remote then
                                do! waitForText "Forward the port from your local machine"
                                do! copied ssh (drag "ssh -N" "user@server")
                                do! copied ssh (doubleClick "ExitOnForwardFailure")
                            else
                                do! waitForText "Finish sign-in in your browser."

                            if rows >= 24 then
                                do! copied url (doubleClick "final")
                                do! copied url (drag "http://" "final")

                            if remote then
                                do! terminal.ClickText("[Cancel sign-in]", token)
                            else
                                device.Push "\u001b"

                            do! waitForText "Sign-in cancelled."
                            do! waitForText "[Sign in with ChatGPT]"
                            Expect.isTrue loginToken.IsCancellationRequested "the worker cancelled the OAuth token"
                            Expect.equal device.Starts 1 "terminal stayed in raw mode"
                            device.Push "\u0003"
                        })

                ()
            }

        testCaseAsync "OAuth deadline allows retry in the same card"
        <| async {
            use fixture = new CompanionPackFixture.PackFixture()
            let mutable attempts = 0

            let signIn _ _ _ _ =
                attempts <- attempts + 1

                Task.FromCanceled<
                    Result<Providers.ChatGptOAuth.Registration, Galatea.Agent.ProviderError * string option>
                 >(
                    CancellationToken(true)
                )

            let services =
                { fixtureServices initial with
                    chatGptStatus = fun _ -> registration LocalState.Unregistered
                    chatGptLogin =
                        fun _ _ ->
                            SetupCommand.loginWith signIn ignore fixture.Root (Path.Combine(fixture.Root, "auth.json"))
                }

            let! _ =
                interact 100 30 services ClientPreferences.defaults (fun device token ->
                    task {
                        do! waitFor device "Download 8 companions" token
                        device.Push "\t\r"
                        do! waitFor device "ChatGPT" token
                        device.Push "\u001b[B\r"
                        do! waitFor device "Sign in with ChatGPT" token
                        device.Push "\r"
                        do! waitFor device "sign-in timed out" token
                        device.Push "\r"

                        while attempts < 2 do
                            do! Task.Delay(10, token)

                        do! waitFor device "sign-in timed out" token
                        device.Push "\u0003"
                    })

            Expect.equal attempts 2 "the same wizard retried the expired login"
        }
        testCaseAsync "In-card OAuth requests consent then advances automatically"
        <| async {
            let mutable state = LocalState.Unregistered
            let consentRequests = ResizeArray<bool>()
            let mutable discoveries = 0

            let services =
                { fixtureServices initial with
                    chatGptStatus = fun _ -> registration state
                    chatGptLogin =
                        fun _ _ consent _ _ ->
                            consentRequests.Add consent

                            state <-
                                if consent then
                                    LocalState.Ready
                                else
                                    LocalState.ConsentRequired

                            Task.FromResult(LoginOutcome.SignedIn false)
                    models =
                        fun source _ ->
                            Expect.equal source (LocalRegistration None) "standalone discovers models locally"

                            discoveries <- discoveries + 1

                            let label =
                                if discoveries = 1 then
                                    "Account model"
                                else
                                    "Updated account model"

                            Task.FromResult(Ok [ SettingsFixtures.availableModel "account-slug" label None None ])
                }

            let! result =
                interact 100 30 services ClientPreferences.defaults (fun device token ->
                    task {
                        do! waitFor device "Download 8 companions" token
                        device.Push "\t\r"
                        do! waitFor device "ChatGPT" token
                        device.Push "\u001b[B\r"
                        do! waitFor device "Sign in with ChatGPT" token
                        device.Push "\r"
                        do! waitFor device "Allow plan access" token
                        device.Push "\r"
                        do! waitFor device "Account model" token

                        let modelRow =
                            device.Text.Split('\n') |> Array.find (fun row -> row.Contains "Account model")

                        Expect.stringContains modelRow "account-slug" "model slug is visible beside its display name"
                        device.Push "r"
                        do! waitFor device "❯ r " token
                        Expect.equal discoveries 1 "typing r in the filter never refreshes"
                        device.Push "\u0012"

                        let! refreshed =
                            Galatea.TestSupport.TestWait.Until((fun () -> discoveries = 2), TimeSpan.FromSeconds 3.)

                        Expect.isTrue refreshed "Ctrl+R refreshes from the model filter"
                        device.Push "\u001b"
                        do! waitFor device "Updated account model" token
                        device.Push "\tr"

                        let! refreshedOutside =
                            Galatea.TestSupport.TestWait.Until((fun () -> discoveries = 3), TimeSpan.FromSeconds 3.)

                        Expect.isTrue refreshedOutside "bare r outside the editor still refreshes"
                        Expect.equal device.Starts 1 "terminal stays live through both OAuth requests"
                        device.Push "\u0003"
                    })

            Expect.isNone result "closing before Step 3 save"
            Expect.sequenceEqual consentRequests [ false; true ] "consent is a distinct OAuth request"
        }
        testCaseAsync "Four concurrent downloads stream progress, refill one slot and keep the published pack on Esc"
        <| async {
            use fixture = new CompanionPackFixture.PackFixture()
            let archive = CompanionPackFixture.packZip fixture ""
            let root = Path.Combine(fixture.Root, "companions")
            let release = CompanionPackFixture.release archive

            let allowFirst =
                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

            let mutable attempts = 0
            let mutable inflight = 0
            let mutable cancelled = 0
            let mutable savedOptions = None

            let preferences =
                { ClientPreferences.defaults with
                    companion =
                        { CompanionOptions.defaults with
                            Display = CellDisplay.Pixel
                        }
                }

            let services =
                { fixtureServices initial with
                    writeKey = fun _ _ -> Ok "/private/deepseek.key"
                    companionPacks = fun () -> CompanionCatalog.discover CancellationToken.None root
                    install =
                        fun spec progress token ->
                            task {
                                let concurrent = Interlocked.Increment(&inflight)
                                Interlocked.Increment(&attempts) |> ignore

                                try
                                    Expect.isLessThanOrEqual concurrent 4 "at most four active installers"

                                    progress
                                        {
                                            DownloadedBytes = spec.Bytes / 2L
                                            TotalBytes = Some spec.Bytes
                                        }

                                    if spec.Id = release.Id then
                                        do! allowFirst.Task.WaitAsync token

                                        return!
                                            CompanionPackInstaller.installFromRelease
                                                (fun _ _ -> Task.FromResult(Ok archive))
                                                root
                                                release
                                                token
                                    else
                                        do! Task.Delay(Timeout.Infinite, token)
                                        return Error "unexpected wake"
                                finally
                                    if token.IsCancellationRequested then
                                        Interlocked.Increment(&cancelled) |> ignore

                                    Interlocked.Decrement(&inflight) |> ignore
                            }
                    saveCompanion =
                        fun _ options ->
                            savedOptions <- Some options
                            Task.FromResult(Ok { preferences with companion = options })
                }

            let! result =
                interact 100 30 services preferences (fun device token ->
                    task {
                        do! waitFor device "Art by ZipZipPipe" token
                        do! waitFor device "Download 8 companions" token
                        Expect.equal attempts 0 "attribution precedes download"
                        device.Push "\r"
                        do! waitFor device "24%" token
                        Expect.equal (Volatile.Read(&inflight)) 4 "four downloads progressed together"
                        allowFirst.SetResult()
                        do! waitFor device "Waking 1 / 8" token
                        do! waitFor device "↓ 50%" token

                        while Volatile.Read(&attempts) < 5 do
                            do! Task.Delay(5, token)

                        device.Push "\u001b"
                        do! waitFor device "Other / Custom" token
                        device.Push "m\u001b[A\u001b[D"
                        do! waitFor device "Pairs with Anthropic" token
                        device.Resize(60, 42)
                        do! waitFor device "╭─ Claude ─────────╮" token
                        do! waitFor device "◆ Claude" token
                        device.Push "\u001b[<0;4;4M\u001b[<0;4;4m"
                        do! waitFor device "Download companion" token
                        Expect.equal attempts 5 "clicking a missing pack waits for consent"
                        device.Push "\u001b"
                        do! waitFor device "◆ Claude" token
                        device.Push "\u001b[<35;25;4M"
                        do! waitFor device "◆ DeepSeek" token
                        device.Push "\r"
                        do! waitFor device "STARTER PRESETS" token
                        device.Push "\r"
                        do! waitFor device "Paste API key" token
                        device.Push "fixture\r"
                        do! waitFor device "Save & finish" token
                        device.Push "\r"
                    })

            Expect.isSome result "model saved"
            Expect.equal attempts 5 "only one queued pack started after the first publish"
            Expect.equal cancelled 4 "all four active downloads unwound"

            let folders = Directory.GetDirectories root |> Array.toList |> Set.ofList

            let pack =
                CompanionPack.load CancellationToken.None (Path.Combine(root, "deepseek"))
                |> Result.defaultWith failtest

            Expect.equal
                folders
                (Set.ofList [ Path.Combine(root, "deepseek"); pack.RootDirectory ])
                "only the published pack and its version remain on disk"

            Expect.equal
                (savedOptions |> Option.map _.Display)
                (Some CellDisplay.Braille)
                "live display selection is saved"

            Expect.equal
                (savedOptions |> Option.map _.Mode)
                (Some(CompanionMode.Character "deepseek"))
                "selected companion stays on stage"
        }
        testCaseAsync "Standalone uses the supervisor lock and writes the model only after confirmation"
        <| async {
            let home = TestPaths.temporaryPath "setup-"

            try
                let services = SetupCommand.services home false

                let! result =
                    interact 100 28 services ClientPreferences.defaults (fun device token ->
                        task {
                            do! waitFor device "Download 8 companions" token
                            device.Push "\t\r"
                            do! waitFor device "Anthropic" token

                            Expect.isFalse
                                (File.Exists(Path.Combine(home, "config.json")))
                                "baseline read is read-only"

                            device.Push "\r"
                            do! waitFor device "Paste API key" token
                            device.Push "fixture\r"
                            do! waitFor device "Save & finish" token
                            device.Push "\r"
                            ()
                        })

                Expect.stringContains
                    result.Value
                    "authentication not checked"
                    "save reports the returned credential readiness"

                let config = Config.load home |> Result.defaultWith failwith

                Expect.equal
                    (config.document.model |> Option.map _.model)
                    ProviderPresets.anthropic.model
                    "atomic config save"

                Expect.isTrue
                    (File.Exists(Path.Combine(home, "supervisor.lock")))
                    "offline writer claimed supervisor lock"

                Expect.isFalse (File.Exists(Path.Combine(home, "host.sock"))) "standalone never started a host"

                let saved =
                    ClientPreferences.load (Path.Combine(home, "tui.json"))
                    |> Result.defaultWith failtest

                Expect.equal saved.companion.Mode CompanionMode.Off "text-only choice persists"
            finally
                if Directory.Exists home then
                    Directory.Delete(home, true)
        }
        testCaseAsync "CLI rejects redirected input and output"
        <| async {
            let start =
                ProcessStartInfo(
                    "dotnet",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                )

            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Galatea.App.dll"))
            start.ArgumentList.Add("setup")
            use child = Process.Start start |> Option.ofObj |> Option.get
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
            let error = child.StandardError.ReadToEndAsync(timeout.Token)
            do! child.WaitForExitAsync(timeout.Token) |> Async.AwaitTask
            let! error = error |> Async.AwaitTask
            Expect.notEqual child.ExitCode 0 "redirected setup fails"
            Expect.stringContains error "requires interactive stdin and stdout" "clear non-TTY message"
        }
    ]

let tests = testList "setup wizard" [ testList "unit" (unitTests @ terminalTests) ]
