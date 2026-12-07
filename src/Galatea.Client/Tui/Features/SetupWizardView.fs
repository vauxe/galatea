namespace Galatea.Tui

open System.Collections.Immutable
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal
open SetupWizard

module internal SetupWizardView =
    type Layout =
        | Tiny
        | Compact
        | Landscape of formColumns: int * stageColumns: int
        | Portrait of stageRows: int

    let layout columns rows preview =
        if columns < 20 || rows < 10 then
            Tiny
        elif preview && rows >= 26 && (columns < 76 || columns < rows * 2) then
            Portrait(max 8 (min (rows - 16) (rows / 2)))
        elif preview && columns >= 76 then
            let formColumns = max (min 54 (columns - 26)) (columns / 2)
            Landscape(formColumns, columns - formColumns)
        else
            Compact

    let viewport columns rows =
        function
        | Landscape(_, width) -> Some(width, rows)
        | Portrait height -> Some(columns, height)
        | _ -> None

    let key id = "setup:" + id
    let private color = TerminalTheme.foreground

    let private bold tone =
        color tone |> Style.withAttributes TextAttributes.Bold

    let private note tone text =
        Ui.spans Wrap [ [ Ui.span text (color tone) ] ]

    let private button dispatch id title message =
        Ui.button title (fun () -> dispatch message) |> Ui.key (key id)

    let private entryInput (palette: TerminalPalette) dispatch field (value: TextEditor) placeholder masked =
        let value = if masked then value.WithoutUndo() else value
        let change next = dispatch (Msg.Edit(field, next))

        let spec =
            {
                Editor = value
                OnChange = change
                Prompt = "❯ "
                PromptStyle = color palette.Accent
                Placeholder = placeholder
                ShowPlaceholderWhenFocused = true
                Wrap = false
                Multiline = false
                MinimumRows = 1
                MaximumRows = 1
            }

        (if masked then Ui.maskedEditor spec else Ui.editor spec)
        |> Ui.key (key (string<Field> field))
        |> Ui.bind (fun bindings ->
            TerminalKeys.configureLineEditing value change bindings

            let bind id action =
                TerminalKeys.bindAction bindings id action

            bind KeyActionId.ComposerExit (fun () -> change (value.DeleteForward()))
            bind KeyActionId.SpaceBack (fun () -> change (value.MoveWordLeft()))

            if not masked then
                TerminalKeys.configurePointerCopy (Msg.CopyFrameText >> dispatch) bindings
                bind KeyActionId.ComposerUndo (fun () -> change (value.Undo()))

            bind KeyActionId.PanelDismiss (fun () -> dispatch Msg.Escape)
            bind KeyActionId.ComposerInterrupt (fun () -> dispatch Msg.Cancel)
            TerminalKeys.configureEditorAccept (fun () -> dispatch Msg.Advance) bindings)

    let private entryFrame (palette: TerminalPalette) label input =
        input
        |> Ui.pad 1 1 0 0
        |> TerminalTheme.inputWell palette
        |> Ui.border
            {
                Style = color palette.Muted
                FocusedStyle = Some(bold palette.SecondaryAccent)
                Title = label
            }

    let private entry palette dispatch field value label placeholder masked =
        entryInput palette dispatch field value placeholder masked
        |> entryFrame palette label

    type private ChoiceRow<'a> =
        | Heading of string
        | Item of 'a * label: string * badge: string * ListValueTone

    let private choices focusable width id rows selected pointerKeys onFocus onActivate =
        let format =
            function
            | Heading title -> title, None
            | Item(_, label, badge, tone) ->
                // The list draws its selection marker in the first two cells.
                let available = max 1 (width - 2)

                let badge =
                    ClientChrome.singleLine badge |> ClientChrome.abbreviate (max 1 (available / 2))

                let label =
                    ClientChrome.singleLine label
                    |> ClientChrome.abbreviate (max 1 (available - TextWidth.measure badge - 1))

                let gap = max 0 (available - TextWidth.measure label - TextWidth.measure badge)
                label + String.replicate gap " " + badge, Some(label.Length + gap, tone)

        let items, columns = List.map format rows |> List.unzip

        let headers =
            rows
            |> List.indexed
            |> List.choose (function
                | i, Heading _ -> Some i
                | _ -> None)
            |> Set.ofList

        let invoke action index =
            match List.tryItem index rows with
            | Some(Item(value, _, _, _)) -> action value
            | _ -> ()

        let element =
            Ui.listBox
                {
                    Items = items |> ImmutableArray.CreateRange
                    SectionHeaders = headers
                    Dividers = Set.empty
                    ActivateOnClick = false
                    StyledRanges = Map.empty
                    ValueColumns = columns |> ImmutableArray.CreateRange
                    ActiveWhenUnfocused = true
                    ViewKey = if focusable then None else Some(key id)
                    Selected =
                        rows
                        |> List.tryFindIndex (function
                            | Item(value, _, _, _) -> value = selected
                            | _ -> false)
                        |> Option.defaultValue -1
                    OnFocus = invoke onFocus
                    OnActivate = invoke onActivate
                }
            |> Ui.pointerRows pointerKeys

        if focusable then element |> Ui.key (key id) else element

    let private providerControls width (palette: TerminalPalette) dispatch (form: ProviderForm) =
        let entry = entry palette dispatch
        let customName, shortName = "Custom provider name", "Custom name"

        let regionTitle narrow region short =
            if narrow then
                $"Region ‹%s{short}›"
            else
                $"Region ‹ %s{region} ›"

        let regionalWidth narrow name =
            let region = regionTitle narrow "International" "Intl"
            TextWidth.measure $"[%s{region}] [%s{name}]"

        let controls =
            [
                match form.choice with
                | ProviderChoice.Existing _ -> ()
                | ProviderChoice.Preset preset ->
                    if preset.kind = ProviderKind.ChatGpt then
                        yield
                            Ui.spans
                                Wrap
                                [
                                    [
                                        TerminalTheme.fieldLabelSpan palette "Sign-in "
                                        Ui.span "Browser OAuth · no API key needed" (color palette.Foreground)
                                    ]
                                ]
                    else
                        let placeholder =
                            match preset.kind with
                            | ProviderKind.Anthropic
                            | ProviderKind.OpenAi -> preset.kind.defaultBaseUrl + " (default)"
                            | _ -> "https://example.com/v1"

                        yield entry Field.Endpoint form.endpoint "Base URL" placeholder false

                    let label, compact =
                        if form.advanced then
                            "Hide custom options", "Hide custom"
                        else
                            customName, shortName

                    let international = ProviderPresets.internationalEndpoint preset

                    let narrow =
                        if international.IsSome then
                            regionalWidth false label > width
                        else
                            TextWidth.measure label + 2 > width

                    yield
                        Ui.flow
                            [
                                match preset.baseUrl, international with
                                | Some domestic, Some international ->
                                    let matches = ProviderKind.matchesOfficialEndpoint form.endpoint.Text

                                    let region, short =
                                        if matches international then "International", "Intl"
                                        elif matches domestic then "China", "CN"
                                        else "Custom", "Custom"

                                    let title = regionTitle narrow region short

                                    yield
                                        button dispatch "region" title Msg.ToggleRegion
                                        |> Ui.bind (fun bindings ->
                                            for key in [ "Left"; "Right" ] do
                                                bindings.Bind(key, fun () -> dispatch Msg.ToggleRegion))
                                | _ -> ()
                                yield button dispatch "advanced" (if narrow then compact else label) Msg.ToggleAdvanced
                            ]

                    if form.advanced then
                        yield entry Field.Name form.name "Provider name" "" false
            ]
            |> Ui.vertical

        // Reserve the same control rows even for read-only and saved providers.
        let buttonRows = if regionalWidth true shortName > width then 2 else 1
        let fieldRows = if form.advanced then 6 else 3

        controls
        |> Ui.fixedHeight (max (fieldRows + buttonRows) (UiMeasure.height controls width))

    let private providerBody settings width (palette: TerminalPalette) dispatch (state: Model) form =
        [
            match settings with
            | None ->
                if state.loading.IsNone then
                    for reason in Option.toList state.baselineError do
                        yield note palette.Attention reason
            | Some settings ->
                let saved, presets =
                    providerChoices (Some settings)
                    |> List.partition (function
                        | ProviderChoice.Existing _ -> true
                        | _ -> false)

                let row choice =
                    match choice with
                    | ProviderChoice.Existing name ->
                        let badge, tone =
                            match settings.provider_readiness.TryFind name with
                            | Some status when status.credential_present -> "✓ ready", ListValueTone.Accent
                            | Some _ when
                                settings.config.providers
                                |> Option.bind (Map.tryFind name)
                                |> Option.exists (fun dto -> dto.kind = ProviderKind.ChatGpt)
                                ->
                                "! sign in", ListValueTone.Attention
                            | Some _ -> "! needs key", ListValueTone.Attention
                            | None -> "unchecked", ListValueTone.Muted

                        Item(choice, name, badge, tone)
                    | ProviderChoice.Preset preset ->
                        let badge =
                            if preset.kind = ProviderKind.ChatGpt then "Sign-in"
                            elif preset = ProviderPresets.compatible then "custom URL"
                            else "API key"

                        Item(choice, preset.label, badge, ListValueTone.Muted)

                let rows =
                    [
                        if not saved.IsEmpty then
                            yield Heading "SAVED PROVIDERS"
                            yield! List.map row saved
                        yield Heading "STARTER PRESETS"
                        yield! List.map row presets
                    ]

                let choose = Msg.SelectProvider >> dispatch

                yield
                    choices true width "providers" rows form.choice [] choose (fun choice ->
                        choose choice
                        dispatch Msg.Advance)

                yield providerControls width palette dispatch form
        ]

    let private credentialBody (data: Data) (palette: TerminalPalette) dispatch (state: Model) credential =
        let switch id label choice =
            button dispatch id label (Msg.SelectCredential choice)

        let entry = entry palette dispatch

        match credential with
        | ApiKey(provider, credential) ->
            let saved label value ready missing replace =
                [
                    Ui.spans
                        Wrap
                        [
                            [
                                TerminalTheme.fieldLabelSpan palette label
                                Ui.span value (color palette.Foreground)
                                if ready then
                                    Ui.span "   ✓ ready" (color palette.Accent)
                                else
                                    Ui.span missing (color palette.Attention)
                            ]
                        ]
                    switch "paste" replace CredentialChoice.Paste
                ]

            match credential with
            | ExistingEnv(name, ready) -> saved "● Environment · " name ready "   ! not set" "Replace with local key"
            | File(_, ready) -> saved "● Key file · " "private" ready "   ! unavailable" "Replace API key"
            | Paste value ->
                [
                    entry Field.Key value "Paste API key" "Hidden input" true
                    if
                        ((baseline data state)
                         |> Option.bind (fun baseline -> savedCredential baseline provider))
                            .IsSome
                    then
                        switch "keep-key" "Keep existing key" CredentialChoice.ExistingFile
                ]
        | ChatGpt(_, Checking _) -> [ note palette.Muted "● ChatGPT · Checking saved sign-in…" ]
        | ChatGpt(_, SigningIn(_, _, prompt, cancelling)) ->
            let label text =
                Ui.spans Wrap [ [ TerminalTheme.fieldLabelSpan palette text ] ] |> Ui.noSelect

            [
                if not cancelling then
                    (match prompt with
                     | None -> note palette.Accent "● ChatGPT · Starting sign-in…"
                     | Some { browserOpened = true } -> note palette.Accent "● ChatGPT · Waiting for browser…"
                     | Some _ -> note palette.Accent "● ChatGPT · Waiting for sign-in…")
                    |> Ui.noSelect
                for prompt in Option.toList prompt do
                    match prompt.sshCommand with
                    | Some ssh ->
                        label "1. SSH tunnel"

                        note palette.Foreground ssh
                        |> Ui.bind (fun bindings ->
                            bindings.DoubleClick <- Some(fun _ -> dispatch (Msg.CopyFrameText ssh)))

                        label "2. Sign-in link"
                    | None -> label "Sign-in link"

                    Ui.spans
                        Wrap
                        [
                            [
                                Ui.span
                                    prompt.url
                                    { color palette.Link with
                                        Link = prompt.url
                                    }
                            ]
                        ]
                    |> Ui.bind (fun bindings ->
                        bindings.DoubleClick <- Some(fun _ -> dispatch (Msg.CopyFrameText prompt.url)))

                    note palette.Muted "Expires in 5 minutes." |> Ui.noSelect
            ]
        | ChatGpt(_, Registered status) ->
            let tone =
                match status.state with
                | Ready
                | Refreshable -> palette.Accent
                | Unregistered
                | SignedOut -> palette.Muted
                | _ -> palette.Attention

            [
                Ui.spans
                    Wrap
                    [
                        [
                            TerminalTheme.fieldLabelSpan palette "● ChatGPT · "
                            Ui.span status.description (color tone)
                        ]
                    ]
                for email in Option.toList status.email do
                    Ui.spans
                        Wrap
                        [
                            [
                                TerminalTheme.fieldLabelSpan palette "Account "
                                Ui.span email (color palette.Foreground)
                            ]
                        ]
                if status.state = Ready || status.state = Refreshable then
                    button dispatch "sign-in-again" "Sign in again" Msg.Login
            ]

    let private modelSummary width (palette: TerminalPalette) (form: ModelForm) =
        let provider = providerName form.credential |> ClientChrome.singleLine
        let credential = credentialReference form.credential |> ClientChrome.singleLine
        let providerLabel = if width < 20 then "Prov " else "Provider "

        let credentialLabel =
            match form.credential with
            | ChatGpt _ -> "Sign-in "
            | ApiKey _ -> "Key "

        let warning =
            match form.credential with
            | ApiKey(_, ExistingEnv(_, false)) -> " (! not set)"
            | ApiKey(_, File(_, false)) -> " (! unavailable)"
            | _ -> ""

        let available =
            max
                0
                (width
                 - TextWidth.measure ("◆ " + providerLabel + " · " + credentialLabel + warning))

        let providerWidth =
            min (TextWidth.measure provider) (max (available / 2) (available - TextWidth.measure credential))

        Ui.spans
            Clip
            [
                [
                    Ui.span "◆ " (color palette.Accent)
                    TerminalTheme.fieldLabelSpan palette providerLabel
                    Ui.span (ClientChrome.abbreviate providerWidth provider) (color palette.Foreground)
                    Ui.span " · " (color palette.Hairline)
                    TerminalTheme.fieldLabelSpan palette credentialLabel
                    Ui.span (ClientChrome.abbreviate (available - providerWidth) credential) (color palette.Foreground)
                    Ui.span warning (color palette.Attention)
                ]
            ]

    let private modelBody
        (data: Data)
        width
        availableBodyRows
        (palette: TerminalPalette)
        dispatch
        feedback
        state
        (form: ModelForm)
        =
        let summary = modelSummary width palette form

        if form.save <> Editing then
            [ summary ]
        else
            let candidates = modelCandidates data state form
            let hasCatalog = not candidates.IsEmpty
            let reserveList = hasCatalog || (discoverySource state form.credential).IsSome
            let query = form.query.Text.Trim()
            let support = reasoning data state form

            let target =
                match form.credential with
                | ChatGpt(provider, _) -> provider.name
                | ApiKey(provider, _) ->
                    match
                        System.Uri.TryCreate(
                            defaultArg provider.endpoint provider.kind.defaultBaseUrl,
                            System.UriKind.Absolute
                        )
                    with
                    | true, NonNull uri -> uri.Host
                    | _ -> provider.name

            let status =
                [
                    match form.discovery, data.models with
                    | Discovering _, None ->
                        let detail = if hasCatalog then "…" else "… Enter a model ID."

                        yield note palette.Muted ("Loading models from " + target + detail)
                    | Discovering _, Some _ -> yield note palette.Muted ("Refreshing models from " + target + "…")
                    | Discovered, Some [] ->
                        yield note palette.Muted ("No models returned by " + target + ". Enter a model ID.")
                    | DiscoveryFailed reason, _ ->
                        yield note palette.Attention ("Could not fetch models (" + reason + "). Enter a model ID.")
                    | Discovered, _ when hasCatalog && query <> "" ->
                        let catalogMatches =
                            candidates
                            |> List.filter (function
                                | ModelCandidate.Catalog _ -> true
                                | ModelCandidate.Custom _ -> false)
                            |> List.length

                        yield
                            note
                                palette.Muted
                                (if catalogMatches = 0 then
                                     "No matching models. Enter saves custom ID."
                                 elif catalogMatches = 1 then
                                     "1 matching model"
                                 else
                                     $"{catalogMatches} matching models")
                    | Unrequested, _ when not hasCatalog -> yield note palette.Muted "Enter a model ID."
                    | _ -> ()

                    for hint in Option.toList state.sandbox do
                        yield note palette.Muted hint

                    yield! Option.toList feedback
                ]
                |> Ui.vertical

            let label, placeholder =
                if hasCatalog then
                    "Filter or custom Model ID", "Type to filter or enter a custom ID"
                else
                    "Model ID", "Enter a model ID"

            let input = entryInput palette dispatch Field.ModelId form.query placeholder false
            let height element = UiMeasure.height element width
            let editorHeight = height (entryFrame palette label input)

            let reasoningControl =
                match support, form.reasoningEffort with
                | ReasoningSupport.Supported(_, preferred), effort ->
                    let value = defaultArg effort preferred

                    Ui.inlineButton
                        (TerminalTheme.reasoningEffortStyle palette value)
                        ("Reasoning ‹ " + value + " ›")
                        (fun () -> dispatch (Msg.CycleReasoning 1))
                    |> Ui.key (key "reasoning")
                    |> Ui.bind (fun bindings ->
                        bindings.Bind("Left", fun () -> dispatch (Msg.CycleReasoning -1))
                        bindings.Bind("Right", fun () -> dispatch (Msg.CycleReasoning 1))
                        bindings.Bind(KeyPress.Of Key.Space, fun () -> dispatch (Msg.CycleReasoning 1)))
                | ReasoningSupport.Unknown, Some value ->
                    note palette.Muted ("Reasoning effort: " + value + " (saved · unverified for this model)")
                | _ -> Ui.empty

            let retry =
                match form.discovery with
                | DiscoveryFailed _ -> true
                | Discovered -> data.models = Some []
                | _ -> false

            let belowList =
                [
                    // Leave room for the editor, status, one list row and the summary.
                    let minimumRows = editorHeight + 3 + (if retry then 1 else 0)

                    if reserveList && availableBodyRows > minimumRows then
                        yield reasoningControl |> Ui.fixedHeight (max 1 (height reasoningControl))
                    else
                        yield reasoningControl

                    if retry then
                        yield button dispatch "refresh" "Refresh models" Msg.RefreshModels

                    yield summary
                ]

            let belowRows = belowList |> List.sumBy height
            let roomForStatus = availableBodyRows - editorHeight - belowRows - 1
            let statusHeight = height status

            let statusRows =
                if not reserveList then statusHeight
                elif statusHeight = 0 then min 1 (max 0 roomForStatus)
                else min statusHeight (max 1 roomForStatus)

            let status =
                if statusHeight > statusRows then
                    Ui.scroll status
                    |> Ui.key (key "model-status")
                    |> Ui.focusable
                    |> Ui.fixedHeight statusRows
                else
                    status |> Ui.fixedHeight statusRows

            let listRows = max 1 (availableBodyRows - editorHeight - statusRows - belowRows)
            let page = max 1 (listRows - 1)

            let editor =
                input
                |> Ui.bind (fun bindings ->
                    bindings.Bind(KeyPress.Of Key.Up, fun () -> dispatch (Msg.MoveModel -1))
                    bindings.Bind(KeyPress.Of Key.Down, fun () -> dispatch (Msg.MoveModel 1))
                    bindings.Bind(KeyPress.Of Key.PageUp, fun () -> dispatch (Msg.MoveModel -page))
                    bindings.Bind(KeyPress.Of Key.PageDown, fun () -> dispatch (Msg.MoveModel page))

                    if form.query.Text = "" then
                        TerminalKeys.bindAction bindings KeyActionId.SpaceBack (fun () -> dispatch Msg.Back)

                        match support with
                        | ReasoningSupport.Supported _ ->
                            bindings.Bind(KeyPress.Of Key.Left, fun () -> dispatch (Msg.CycleReasoning -1))
                            bindings.Bind(KeyPress.Of Key.Right, fun () -> dispatch (Msg.CycleReasoning 1))
                        | _ -> ())
                |> entryFrame palette label

            let list =
                if hasCatalog then
                    let rows =
                        candidates
                        |> List.mapi (fun index candidate ->
                            match candidate with
                            | ModelCandidate.Catalog(slug, display) ->
                                let badge =
                                    if display = slug then
                                        modelBadge data state form.credential slug
                                    else
                                        slug

                                Item(index, display, badge, ListValueTone.Muted)
                            | ModelCandidate.Custom slug ->
                                Item(index, "Use custom ID: " + slug, "custom", ListValueTone.Muted))

                    let pointerKeys =
                        candidates
                        |> List.map (function
                            | ModelCandidate.Catalog(slug, _) -> Some("catalog:" + slug)
                            | ModelCandidate.Custom slug -> Some("custom:" + slug))

                    choices
                        false
                        width
                        "models"
                        rows
                        (selectedModelIndex candidates form)
                        pointerKeys
                        (Msg.SelectModel >> dispatch)
                        ignore
                    |> Ui.bind (fun bindings ->
                        bindings.ListClick <-
                            Some(fun _ _ ->
                                bindings.Focus.Focus(key "ModelId")
                                false))
                else
                    Ui.empty

            [
                yield editor
                yield status
                if reserveList then
                    yield list |> Ui.fixedHeight listRows
                yield! belowList
            ]

    let private progressRail (data: Data) width (palette: TerminalPalette) state =
        let step = stepNumber state

        let signIn =
            match state.step with
            | Provider {
                           choice = ProviderChoice.Preset preset
                       } -> preset.kind = ProviderKind.ChatGpt
            | Provider {
                           choice = ProviderChoice.Existing name
                       } ->
                (baseline data state)
                |> Option.bind _.config.providers
                |> Option.bind (Map.tryFind name)
                |> Option.exists (fun dto -> dto.kind = ProviderKind.ChatGpt)
            | Credential(ChatGpt _)
            | Model { credential = ChatGpt _ } -> true
            | _ -> false

        let credential = if signIn then "Sign-in" else "Key"
        let labels = [ "Character"; "Provider"; credential; "Model" ]

        // Each marker and number takes three cells, plus a connector between steps.
        let markersWidth = labels.Length * 3
        let labelsWidth = labels |> List.sumBy (fun label -> 1 + TextWidth.measure label)
        let showAll = markersWidth + labelsWidth + labels.Length - 1 <= width
        let activeWidth = 1 + TextWidth.measure labels[step - 1]
        let showActive = markersWidth + activeWidth + labels.Length - 1 <= width

        let textWidth =
            markersWidth
            + (if showAll then labelsWidth
               elif showActive then activeWidth
               else 0)

        let connector =
            if textWidth + 3 * (labels.Length - 1) <= width then
                " ─ "
            else
                "─"

        [
            for index, label in List.indexed labels do
                let number = index + 1

                if index > 0 then
                    yield Ui.span connector (color palette.Hairline)

                let marker, style =
                    if number = step then "◆", bold palette.Accent
                    elif number < step then "✓", color palette.Accent
                    else "○", color palette.Muted

                let title =
                    if showAll || (step = number && showActive) then
                        " " + label
                    else
                        ""

                yield Ui.span $"%s{marker} %d{number}%s{title}" style
        ]
        |> List.singleton
        |> Ui.spans Clip

    let private credentialDialogue =
        function
        | ApiKey(_, Paste _) -> "Paste your API key. Stored locally for your account."
        | ApiKey(_, File(_, true)) -> "Saved API key is ready."
        | ApiKey(_, File(_, false)) -> "Saved key file is unavailable. Paste a new key."
        | ApiKey(_, ExistingEnv(_, true)) -> "Configured environment key is ready."
        | ApiKey(_, ExistingEnv(_, false)) -> "Configured environment key is not set. Paste a local key to use now."
        | ChatGpt(_, Registered { state = Ready | Refreshable }) -> "ChatGPT connected."
        | ChatGpt(_, Checking _) -> "Checking your sign-in…"
        | ChatGpt(_, SigningIn(_, _, _, true)) -> "Cancelling sign-in…"
        | ChatGpt(_, SigningIn(_, _, None, false)) -> "Starting sign-in…"
        | ChatGpt(_, SigningIn(_, _, Some { sshCommand = Some _ }, false)) ->
            "Forward the port from your local machine, then open the link."
        | ChatGpt(_, SigningIn(_, _, Some { browserOpened = true }, false)) -> "Finish sign-in in your browser."
        | ChatGpt(_, SigningIn _) -> "Open this link in your browser to sign in."
        | ChatGpt(_, Registered { state = ConsentRequired }) -> "Allow Galatea to use your ChatGPT plan."
        | ChatGpt _ -> "Sign in with ChatGPT to continue."

    let private keybar width full short =
        if TextWidth.measure full <= width then full
        elif TextWidth.measure short <= width then short
        else "Enter · Esc"

    let private card (data: Data) (palette: TerminalPalette) dispatch state width availableRows =
        let innerWidth = width - 4

        let primary id title message =
            Ui.styledButton (bold palette.Accent) title (fun () -> dispatch message)
            |> Ui.key (key id)

        let back =
            button dispatch "back" (if state.mode = ManageChatGpt then "Done" else "Back") Msg.Back

        let dialogue, keys, actions =
            match state.step with
            | Provider _ ->
                let settings = baseline data state

                (if settings.IsSome then "Choose a provider."
                 elif state.loading.IsSome then "Loading settings…"
                 else "Settings unavailable."),
                (if settings.IsNone && state.loading.IsSome then
                     if data.preferences.avatar.IsNone then
                         "Esc back · Ctrl+C exit"
                     else
                         "Esc skip · Ctrl+C exit"
                 elif settings.IsNone then
                     if data.preferences.avatar.IsNone then
                         "Enter retry · Esc back · Ctrl+C exit"
                     else
                         "Enter retry · Esc skip · Ctrl+C exit"
                 elif data.preferences.avatar.IsNone then
                     keybar
                         innerWidth
                         "↑↓ select · Tab fields · Enter continue · Esc back"
                         "↑↓ · Tab · Enter · Esc back · ^C exit"
                 else
                     keybar
                         innerWidth
                         "↑↓ select · Tab fields · Enter continue · Esc skip"
                         "↑↓ · Tab · Enter · Esc skip"),
                [
                    if state.loading.IsNone then
                        yield primary "advance" (if settings.IsSome then "Continue" else "Retry") Msg.Advance
                    if data.preferences.avatar.IsNone then
                        yield back
                ]
            | Credential credential ->
                credentialDialogue credential,
                (match credential with
                 | ChatGpt(_, Checking _) -> "Esc back · Ctrl+C exit"
                 | ChatGpt(_, SigningIn(_, _, _, true)) -> ""
                 | ChatGpt(_, SigningIn _) -> keybar innerWidth "Select text to copy · Esc cancel" "Esc cancel"
                 | _ ->
                     keybar
                         innerWidth
                         "Enter continue · Tab switch · Esc back · Ctrl+C exit"
                         "Enter · Tab · Esc back · ^C exit"),
                [
                    match credential with
                    | ChatGpt(_, SigningIn(_, _, _, true)) -> ()
                    | ChatGpt(_, SigningIn _) -> yield button dispatch "cancel-login" "Cancel sign-in" Msg.CancelLogin
                    | ChatGpt(_, Checking _) -> yield back
                    | _ ->
                        let label =
                            match credential with
                            | ChatGpt(_, Registered { state = ConsentRequired }) -> "Allow plan access"
                            | ChatGpt(_, Registered status) when status.state <> Ready && status.state <> Refreshable ->
                                "Sign in with ChatGPT"
                            | ChatGpt _ when state.mode = ManageChatGpt -> "Done"
                            | ApiKey(_, (File(_, false) | ExistingEnv(_, false))) -> "Continue anyway"
                            | _ -> "Continue"

                        yield primary "advance" label Msg.Advance

                        match credential with
                        | ChatGpt(_, Registered { state = Ready | Refreshable }) when state.mode = ManageChatGpt ->
                            yield button dispatch "choose-model" "Choose model…" Msg.ChooseChatGptModel
                        | _ -> yield back
                ]
            | Model form ->
                let hasCatalog = hasCatalogModels data state form.credential

                let hasReasoning =
                    match reasoning data state form with
                    | ReasoningSupport.Supported _ -> true
                    | _ -> false

                let escHint =
                    if hasCatalog && form.query.Text <> "" then
                        "Esc clear"
                    else
                        "Esc back"

                (match form.save with
                 | Editing -> "Choose a default model."
                 | WritingKey _ -> "Saving API key…"
                 | SavingConfig _ -> "Saving configuration…"),
                (if form.save = Editing then
                     if hasCatalog && hasReasoning && form.query.Text = "" then
                         keybar
                             innerWidth
                             "↑↓ select · ←→ effort · Tab · Enter save · Esc back"
                             "↑↓ · ←→ effort · Tab · Enter · Esc"
                     elif hasCatalog then
                         keybar
                             innerWidth
                             ("↑↓ select · Tab switch · Enter save · " + escHint)
                             ("↑↓ · Tab · Enter · " + escHint)
                     elif (discoverySource state form.credential).IsSome then
                         keybar
                             innerWidth
                             "Enter save · Tab switch · Ctrl+R refresh · Esc back"
                             "Enter · Tab · Esc back"
                     else
                         keybar innerWidth "Enter save · Tab switch · Esc back" "Enter · Tab · Esc back"
                 else
                     ""),
                (if form.save <> Editing then
                     []
                 else
                     [
                         primary "advance" (if state.attached then "Save & launch" else "Save & finish") Msg.Advance
                         back
                     ])
            | Companion _ -> "", "", []

        let step = stepNumber state

        let rule =
            Ui.styled (color palette.Hairline) (String.replicate innerWidth "─")
            |> Ui.noSelect

        let hint element =
            match state.step with
            | Credential(ChatGpt(_, SigningIn _)) -> Ui.noSelect element
            | _ -> element

        let feedback =
            state.feedback
            |> Option.map (function
                | Confirm text -> note palette.Accent text
                | Problem reason
                | CopyProblem reason -> note palette.Attention reason
                | Notice text -> note palette.Muted text)

        let editingModel =
            match state.step with
            | Model { save = Editing } -> true
            | _ -> false

        let footerFeedback = if editingModel then None else feedback

        let navigation =
            Ui.vertical
                [
                    rule
                    if not actions.IsEmpty then
                        Ui.flow actions
                    if footerFeedback.IsNone && keys <> "" then
                        Ui.styled (color palette.Muted) keys |> hint
                ]

        let footer =
            match footerFeedback with
            | None -> navigation
            | Some message ->
                // Keep the rail, one body row, borders and actions visible even for a long provider error.
                let maxRows = max 1 (availableRows - 4 - UiMeasure.height navigation innerWidth)

                let banner =
                    if UiMeasure.height message innerWidth <= maxRows then
                        message
                    else
                        Ui.scroll message
                        |> Ui.key (key "feedback")
                        |> Ui.focusable
                        |> Ui.fixedHeight maxRows

                Ui.vertical [ banner |> hint; navigation ]

        let chromeRows = 3 + UiMeasure.height footer innerWidth
        let maxScrollRows = availableRows - chromeRows

        let headerElements =
            [
                yield
                    Ui.spans
                        Wrap
                        [
                            [
                                Ui.span "▐ " (color palette.SecondaryAccent)
                                Ui.span dialogue (color palette.Foreground)
                            ]
                        ]
                    |> hint
                if not editingModel then
                    for hint in Option.toList state.sandbox do
                        yield note palette.Muted hint
            ]

        let headerRows =
            headerElements
            |> List.sumBy (fun element -> UiMeasure.height element innerWidth)

        let body =
            match state.step with
            | Provider form -> providerBody (baseline data state) innerWidth palette dispatch state form
            | Credential credential -> credentialBody data palette dispatch state credential
            | Model form -> modelBody data innerWidth (maxScrollRows - headerRows) palette dispatch feedback state form
            | Companion _ -> []

        let elements = headerElements @ body

        // Size content-height lists here. The model list already uses the same height as its paging bindings.
        let controlRows =
            elements
            |> List.sumBy (fun element ->
                match element.Node, element.Height with
                | ListBox _, Size.Content -> 0
                | _ -> UiMeasure.height element innerWidth)

        let bodyContent =
            elements
            |> List.map (fun element ->
                match element.Node, element.Height with
                | ListBox spec, Size.Content ->
                    element
                    |> Ui.fixedHeight (min spec.Items.Length (max 1 (maxScrollRows - controlRows)))
                | _ -> element)
            |> Ui.vertical

        let bodyHeight = UiMeasure.height bodyContent innerWidth
        let scrollRows = min bodyHeight maxScrollRows
        let cardHeight = chromeRows + scrollRows

        let body =
            let scroll =
                Ui.scroll bodyContent
                |> Ui.key (key $"body-%d{step}")
                |> Ui.fixedHeight scrollRows

            match state.step with
            | Credential(ChatGpt(_, SigningIn _)) when bodyHeight > scrollRows -> Ui.focusable scroll
            | _ -> scroll

        let element =
            Ui.vertical
                [
                    if state.mode = ManageChatGpt then
                        let name =
                            match state.step with
                            | Credential(ChatGpt(provider, _)) -> provider.name
                            | _ -> ""

                        note palette.Accent ("ChatGPT sign-in · " + name)
                    else
                        progressRail data innerWidth palette state
                    body
                    footer
                ]
            |> Ui.pad 1 1 0 0
            |> Ui.border
                {
                    Style = color palette.Hairline
                    FocusedStyle = None
                    Title = "◇ Galatea"
                }
            |> Ui.paint Style.Default
            |> Ui.fixedWidth width
            |> Ui.fixedHeight cardHeight
            |> Ui.bind (fun bindings ->
                match state.step with
                | Model form when form.save = Editing && (discoverySource state form.credential).IsSome ->
                    bindings.Bind("Ctrl+R", fun () -> dispatch Msg.RefreshModels)
                    bindings.Bind("r", fun () -> dispatch Msg.RefreshModels)
                | _ -> ())

        element, cardHeight

    let stage (palette: TerminalPalette) width height (pack: CompanionPack) backdrop =
        let name =
            ClientChrome.singleLine pack.DisplayName |> ClientChrome.abbreviate (width - 4)

        let plate =
            Ui.styled (bold palette.Foreground) (" ◇ " + name + " ")
            |> Ui.noSelect
            |> Ui.frostedScrim palette.Scrim 0.65
            |> Ui.fixedHeight 1
            |> Ui.placed 0 (height - 1)
            |> Ui.pointerTransparent

        Ui.layers [ Ui.backdrop backdrop; Ui.layer plate ]

    let renderWithGallery tileFrame (data: Data) (palette: TerminalPalette) dispatch state columns rows layout stage =
        let card = card data palette dispatch state

        let centered paneWidth paneRows width =
            let form, height = card width paneRows
            let gap = max 0 (paneRows - height)
            let top = if layout = Compact then gap * 2 / 5 else gap / 2

            form |> Ui.placed ((paneWidth - width) / 2) top

        let screen =
            match state.step, layout with
            | _, Tiny ->
                let message = "Resize terminal to continue."
                let width = min columns (TextWidth.measure message)
                let label = Ui.wrapped message |> Ui.fixedWidth width

                label
                |> Ui.placed ((columns - width) / 2) (max 0 ((rows - UiMeasure.height label width) / 2))
            | Companion form, _ -> SetupRosterView.render data palette dispatch state form columns rows tileFrame
            | _, Landscape(width, _) ->
                Ui.horizontal
                    [
                        centered width rows (min 58 width) |> Ui.fixedWidth width
                        defaultArg stage Ui.empty |> Ui.fill
                    ]
                |> Ui.fill
            | _, Portrait height ->
                let paneRows = rows - height
                let cardWidth = if columns <= 22 then columns else min 66 (columns - 2)

                Ui.vertical
                    [
                        defaultArg stage Ui.empty |> Ui.fixedHeight height
                        centered columns paneRows cardWidth
                    ]
                |> Ui.fill
            | _ -> centered columns rows (min 66 (max 20 (columns - 2)))

        screen
        |> Ui.region "setup"
        |> Ui.focusScope
        |> Ui.bind (fun bindings ->
            bindings.Bind("Esc", fun () -> dispatch Msg.Escape)

            if layout <> Tiny then
                TerminalKeys.configureNavigation bindings
                TerminalKeys.bindAction bindings KeyActionId.SpaceBack (fun () -> dispatch Msg.Back)
                bindings.Bind("Ctrl+S", fun () -> dispatch Msg.Advance)
                bindings.Bind("Enter", fun () -> dispatch Msg.Advance)
                bindings.Bind("Up", fun () -> bindings.Focus.FocusVertical -1)
                bindings.Bind("Down", fun () -> bindings.Focus.FocusVertical 1)

            bindings.Bind("Ctrl+C", fun () -> dispatch Msg.Cancel))

    let render data palette dispatch state columns rows layout stage =
        renderWithGallery (fun _ _ _ _ -> None) data palette dispatch state columns rows layout stage
