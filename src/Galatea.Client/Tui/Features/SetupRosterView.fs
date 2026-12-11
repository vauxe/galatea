namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal
open SetupWizard

module internal SetupControls =
    open PanelWidgets

    let color = TerminalTheme.foreground

    let bold tone =
        color tone |> Style.withAttributes TextAttributes.Bold

    let fieldNote palette label value tone =
        Ui.spans Wrap [ [ TerminalTheme.fieldLabelSpan palette label; Ui.span value (color tone) ] ]

    let key id = "setup:" + id

    let frame tone title =
        Ui.border
            {
                Style = color tone
                FocusedStyle = None
                Title = title
            }

    let cardFrame tone padX padY =
        Ui.pad padX padX padY padY >> frame tone "◇ Galatea"

    let button key dispatch id title message =
        Ui.button title (fun () -> dispatch message) |> Ui.key (key id)

    let primary key (palette: TerminalPalette) dispatch id title message =
        Ui.styledButton (bold palette.Accent) title (fun () -> dispatch message)
        |> Ui.key (key id)

    let rule (palette: TerminalPalette) width =
        Ui.styled (color palette.Hairline) (String.replicate width "─")

    let keybar width full short fallback =
        if TextWidth.measure full <= width then full
        elif TextWidth.measure short <= width then short
        else fallback

    let feedback (palette: TerminalPalette) =
        function
        | Confirm text -> coloredNote palette.Accent text
        | Problem reason
        | CopyProblem reason -> coloredNote palette.Attention reason
        | Notice text -> coloredNote palette.Muted text

module internal SetupRosterView =
    open PanelWidgets
    open SetupControls

    let private mib (bytes: int64) = float bytes / (1024. * 1024.)

    let private percent downloaded total =
        int (Math.Clamp(Math.Round(100. * float downloaded / float total), 0., 100.))

    let private progressBar width (palette: TerminalPalette) downloaded total =
        let percentage = percent downloaded total
        let amount = $"{mib downloaded:F1} / {mib total:F1} MiB · %d{percentage}%%"
        let cells = Math.Clamp(width - TextWidth.measure amount - 1, 4, 16)
        let filled = cells * percentage / 100

        let bar =
            [
                Ui.span (String.replicate filled "━") (color palette.Accent)
                Ui.span (String.replicate (cells - filled) "░") (color palette.Hairline)
            ]

        if cells + 1 + TextWidth.measure amount <= width then
            Ui.spans Wrap [ bar @ [ Ui.span (" " + amount) (color palette.Foreground) ] ]
        else
            Ui.vertical [ Ui.spans Wrap [ bar ]; coloredNote palette.Foreground amount ]

    type Geometry =
        | Strip
        | Grid
        | Compact

    let geometry columns rows =
        if columns >= 180 && rows >= 14 then Strip
        elif columns >= 60 && rows >= 26 then Grid
        else Compact

    let private centered columns rows width content =
        let height = min rows (UiMeasure.height content width)

        content
        |> Ui.fixedWidth width
        |> Ui.fixedHeight height
        |> Ui.placed ((columns - width) / 2) ((rows - height) / 2)

    let private rosterFeedback palette (state: Model) =
        let confirm, notice =
            state.feedback
            |> Option.map (fun message ->
                let banner = feedback palette message

                match message with
                | Confirm _ -> Some banner, []
                | _ -> None, [ banner ])
            |> Option.defaultValue (None, [])

        let scanWarning =
            match state.packDiagnostics with
            | first :: rest ->
                let more = if rest.IsEmpty then "" else $" (+%d{rest.Length} more)"
                [ Ui.styled (color palette.Attention) ("Local pack scan: " + first + more) ]
            | [] -> []

        confirm, notice, scanWarning

    let private rosterFooter
        key
        (palette: TerminalPalette)
        dispatch
        columns
        (form: CompanionForm)
        confirm
        scanWarning
        (downloading: Download option)
        =
        let btn = button key dispatch

        let toggle label value =
            if columns >= 76 then
                label + " ‹ " + value + " ›"
            else
                label + " ‹" + value + "›"

        let controls =
            Ui.flow
                [
                    btn "display" (toggle "Display" form.options.Display.Key) Msg.ChangeDisplay
                    btn "color" (toggle "Color" form.options.Color.Key) Msg.ChangeColor
                    btn "off" "Text only" Msg.SkipCharacter
                ]

        let wallKeys =
            "↑↓←→ / hover preview · Enter select · m display · c color · Esc skip"

        let shortWallKeys = "↑↓←→ · Enter · m/c · Esc skip"

        match downloading with
        | Some job ->
            Ui.vertical
                [
                    yield! Option.toList confirm
                    if job.cancelling then
                        coloredNote palette.Attention "Cancelling download…"
                    else
                        btn "cancel-download" "Cancel download" Msg.Escape
                        |> Ui.bind (fun bindings -> bindings.HoverEnter <- Some(fun () -> dispatch (Msg.FocusTile 4)))
                ]
        | None ->
            Ui.vertical
                [
                    yield! scanWarning
                    controls
                    match confirm with
                    | Some message -> message
                    | None -> Ui.styled (color palette.Muted) (keybar columns wallKeys shortWallKeys "Enter · Esc skip")
                ]

    let private pairingCaption (palette: TerminalPalette) (spec: PackReleaseSpec) =
        fieldNote palette "Pairs with " (ProviderPresets.pairingLabel spec.Id) palette.Foreground

    let private highlighted data form index =
        index = form.focus
        && (form.activity = Idle
            || (tiles[index] |> Option.exists (installed data >> Option.isSome)))

    let private wallSlots columns height layout =
        let across = if layout = Grid then 3 else 9
        let down = 9 / across

        let extent total count i =
            (i + 1) * total / count - i * total / count

        [
            for y in 0 .. down - 1 ->
                let h = extent height down y
                [ for x in 0 .. across - 1 -> y * across + x, extent columns across x, h ]
        ]

    let private compactSlot palette columns height spec =
        let width = columns - columns / 2 - 2
        let caption = pairingCaption palette spec
        width, height - 1 - UiMeasure.height caption width, caption

    let gallerySlots data palette (state: Model) form columns rows =
        let layout = geometry columns rows
        let confirm, _, scanWarning = rosterFeedback palette state

        let slots downloading =
            let footer =
                rosterFooter key palette ignore columns form confirm scanWarning downloading

            let height = rows - UiMeasure.height footer columns

            match layout with
            | Grid
            | Strip ->
                wallSlots columns height layout
                |> List.collect id
                |> List.choose (fun (index, width, height) ->
                    tiles[index]
                    |> Option.bind (installed data)
                    |> Option.map (fun pack -> width - 2, height - 3, pack, not (highlighted data form index)))
            | Compact when downloading.IsNone && columns >= 76 ->
                [
                    for spec in Option.toList (tiles |> List.tryItem form.focus |> Option.flatten) do
                        for pack in Option.toList (installed data spec) do
                            let width, height, _ = compactSlot palette columns height spec
                            yield width, height, pack, false
                ]
            | Compact -> []

        match form.activity with
        | Idle -> slots None
        | Downloading job when layout <> Compact -> slots (Some job)
        | _ -> []

    let render key (data: Data) (palette: TerminalPalette) dispatch (state: Model) form columns rows tileFrame =
        let btn = button key dispatch

        let primary = primary key palette dispatch

        let cardWidth = min 68 (columns - 2)
        let spacious = rows >= 22
        let padX, padY = if spacious then 2, 1 else 1, 0
        let innerWidth = cardWidth - 2 - 2 * padX

        let label full short =
            if TextWidth.measure full + 2 <= innerWidth then
                full
            else
                short

        let confirm, notice, scanWarning = rosterFeedback palette state

        let size (spec: PackReleaseSpec) = $"↓ {mib spec.Bytes:F1} MiB"

        let card (title, description, details, download, secondary, keys) =
            let blank = Ui.empty |> Ui.fixedHeight 1
            let heading = Ui.spans Wrap [ [ Ui.span title (bold palette.Foreground) ] ]

            let body =
                Ui.vertical
                    [
                        if innerWidth >= TextWidth.measure title + 8 then
                            Ui.horizontal [ heading; Ui.styled (color palette.Muted) "1 / 4" |> Ui.width Size.Content ]
                        else
                            heading
                        if spacious then
                            blank
                        Ui.wrapped description
                        if spacious then
                            blank
                        yield! details
                        if spacious && not notice.IsEmpty then
                            blank
                        yield! notice
                    ]

            let extraGap =
                if UiMeasure.width download + UiMeasure.width secondary + 3 <= innerWidth then
                    2
                else
                    0

            let footer =
                Ui.vertical
                    [
                        if spacious then
                            blank
                        rule palette innerWidth
                        if spacious then
                            blank
                        Ui.flow [ download |> Ui.pad 0 extraGap 0 0; secondary ]
                        if rows >= 24 then
                            blank
                        match confirm with
                        | Some message -> message
                        | None -> Ui.styled (color palette.Muted) (keybar innerWidth keys "Enter · Esc" "Enter · Esc")
                    ]

            let available = rows - 2 - 2 * padY - UiMeasure.height footer innerWidth

            Ui.vertical
                [
                    Ui.scroll body
                    |> Ui.key (key "roster-body")
                    |> Ui.fixedHeight (min (UiMeasure.height body innerWidth) available)
                    footer
                ]
            |> cardFrame palette.Hairline padX padY
            |> centered columns rows cardWidth

        let statusCard width message footer =
            Ui.vertical
                [
                    Ui.wrapped message
                    yield! notice
                    yield! Option.toList confirm
                    yield! footer
                ]
            |> cardFrame palette.Hairline 1 0
            |> centered columns rows (min width (columns - 2))

        match form.activity with
        | ConfirmDownload spec ->
            card (
                spec.DisplayName,
                "Download this companion? " + size spec,
                [ coloredNote palette.Muted ("Art by " + spec.Author + " · " + spec.License) ],
                primary "download" (label "Download companion" "Download") Msg.Download,
                btn "back" "Back" Msg.Escape,
                "Enter confirm · Tab switch · Esc back"
            )
        | SavingCompanion _ -> statusCard 36 "Saving companion preferences…" []
        | OfferDownload when state.packScan.IsSome ->
            statusCard 32 "Checking local companions…" [ coloredNote palette.Muted "Esc skip · Ctrl+C exit" ]
        | OfferDownload ->
            let caption =
                if not form.failures.IsEmpty then
                    label "Retry · Download 8 companions" "Retry"
                else
                    label "Download 8 companions" "Download 8"

            let download = primary "download" caption Msg.Download
            let totalBytes = CompanionReleaseCatalog.all |> List.sumBy _.Bytes

            card (
                "Character companions",
                $"Download 8 animated 2D companions ({mib totalBytes:F1} MiB), or skip for text only.",
                [
                    yield! scanWarning
                    CompanionReleaseCatalog.all
                    |> List.map tileName
                    |> String.concat " · "
                    |> coloredNote palette.Foreground
                    coloredNote palette.Muted "Art by ZipZipPipe · CC-BY-NC-SA-4.0 & author sharing statement"
                ],
                download,
                btn "skip" (label "Skip · Text only" "Text only") Msg.SkipCharacter,
                "Enter confirm · Tab switch · Esc skip"
            )
        | _ ->
            let layout = geometry columns rows

            let downloading =
                match form.activity with
                | Downloading job -> Some job
                | _ -> None

            let interactive = form.activity = Idle
            let active index = interactive && index = form.focus

            let highlighted = highlighted data form

            let footer =
                rosterFooter key palette dispatch columns form confirm scanWarning downloading

            let height = rows - UiMeasure.height footer columns

            let activeBytes job (spec: PackReleaseSpec) =
                job.active
                |> Map.toSeq
                |> Seq.tryPick (fun (_, (release, downloaded)) ->
                    if release.Id = spec.Id then
                        Some(min downloaded spec.Bytes)
                    else
                        None)

            let badge index spec =
                let ready = (installed data spec).IsSome

                match downloading, downloading |> Option.bind (fun job -> activeBytes job spec) with
                | Some _, _ when ready -> "✓"
                | _ when form.failures.ContainsKey spec.Id -> "! retry"
                | _, Some downloaded -> $"↓ %d{percent downloaded spec.Bytes}%%"
                | Some job, _ when job.pending |> List.exists (fun release -> release.Id = spec.Id) -> "waiting…"
                | _ when not ready -> size spec
                | _ when active index -> "◆ Ready"
                | _ -> ""

            let dossier width =
                let contents =
                    match downloading, (tiles |> List.tryItem form.focus |> Option.flatten) with
                    | Some job, _ ->
                        let chosen =
                            if job.selectWhenReady then
                                job.active.Values |> Seq.tryHead |> Option.map fst
                            else
                                None

                        let releases =
                            chosen
                            |> Option.map List.singleton
                            |> Option.defaultValue CompanionReleaseCatalog.all

                        let complete, incomplete =
                            releases |> List.partition (installed data >> Option.isSome)

                        let downloaded =
                            (complete |> List.sumBy _.Bytes)
                            + (incomplete |> List.sumBy (fun spec -> defaultArg (activeBytes job spec) 0L))

                        [
                            Ui.styled
                                (bold palette.Accent)
                                (if chosen.IsSome then
                                     "Waking companion"
                                 else
                                     $"Waking %d{complete.Length} / %d{releases.Length}")
                            for spec in Option.toList chosen do
                                Ui.text (tileName spec)
                            progressBar width palette downloaded (releases |> List.sumBy _.Bytes)
                        ]
                    | None, Some spec ->
                        [
                            Ui.styled (bold palette.Accent) ("◆ " + tileName spec)
                            pairingCaption palette spec
                            match form.failures.TryFind spec.Id with
                            | Some message -> Ui.wrapped message
                            | None when (installed data spec).IsNone -> Ui.wrapped (size spec)
                            | None -> ()
                        ]
                    | None, None ->
                        [
                            Ui.spans Wrap [ [ Ui.span "Other / Custom model" (bold palette.Accent) ] ]
                            Ui.wrapped "Ollama · OpenRouter · any API"
                        ]

                Ui.vertical (contents @ notice)

            let bindTile index content =
                let hit =
                    Ui.canvas
                        {
                            Measure = (fun _ -> 1)
                            Focusable = active index
                            Draw = ignore
                        }
                    |> Ui.fill
                    |> Ui.key (key $"tile-%d{index}")
                    |> Ui.bind (fun b ->
                        if interactive || downloading.IsSome then
                            b.HoverEnter <- Some(fun () -> dispatch (Msg.FocusTile index))

                        if interactive then
                            let focus i = dispatch (Msg.FocusTile i)
                            let move delta = focus ((index + delta + 9) % 9)

                            let horizontal delta =
                                if layout = Grid then
                                    focus (index / 3 * 3 + (index % 3 + delta + 3) % 3)
                                else
                                    move delta

                            b.Click <- Some(fun _ -> dispatch (Msg.PickTile index))
                            b.Bind("Enter", fun () -> dispatch (Msg.PickTile index))
                            b.Bind("Left", fun () -> horizontal -1)
                            b.Bind("Right", fun () -> horizontal 1)
                            let stride = if layout = Grid then 3 else 1
                            b.Bind("Up", fun () -> move -stride)
                            b.Bind("Down", fun () -> move stride)
                            b.Wheel <- Some(fun delta _ -> dispatch (Msg.ScrollTiles delta)))

                Ui.layers [ Ui.backdrop content; Ui.layer hit ]

            let art index width height spec =
                installed data spec
                |> Option.bind (fun pack -> tileFrame width height pack (not (highlighted index)))
                |> Option.map (fun (image: TerminalFrame.Image) ->
                    Ui.canvas
                        {
                            Measure = (fun _ -> height)
                            Focusable = false
                            Draw = fun painter -> image.Draw painter
                        }
                    |> Ui.fill)
                |> Option.defaultValue Ui.empty

            let tile index width height =
                let body, title =
                    match tiles[index] with
                    | None ->
                        let inset = if width >= 24 then 2 else 0
                        let content = dossier (width - 2 - inset * 2) |> Ui.pad inset inset 0 0

                        content
                        |> Ui.pad 0 0 (max 0 ((height - 2 - UiMeasure.height content (width - 2)) / 2)) 0,
                        "◇ Galatea"
                    | Some spec ->
                        Ui.vertical
                            [
                                art index (width - 2) (height - 3) spec |> Ui.fill
                                Ui.styled (color palette.SecondaryAccent) (badge index spec) |> Ui.fixedHeight 1
                            ],
                        tileName spec

                body
                |> frame
                    (if highlighted index then
                         palette.Accent
                     else
                         palette.Hairline)
                    title
                |> bindTile index
                |> Ui.fixedWidth width
                |> Ui.fixedHeight height

            let wall =
                match layout with
                | Grid
                | Strip ->
                    [
                        for row in wallSlots columns height layout do
                            let _, _, h = List.head row

                            row
                            |> List.map (fun (index, w, h) -> tile index w h)
                            |> Ui.horizontal
                            |> Ui.fixedHeight h
                    ]
                    |> Ui.vertical
                | Compact when downloading.IsSome ->
                    let width = min 58 (columns - 2)
                    let hub = dossier (width - 2)

                    let statuses =
                        [
                            for index, release in List.indexed tiles do
                                for spec in Option.toList release do
                                    yield
                                        Ui.styled
                                            (color palette.SecondaryAccent)
                                            (tileName spec + " " + badge index spec)
                                        |> Ui.pad 0 2 0 0
                        ]
                        |> Ui.flow

                    Ui.vertical
                        [
                            hub
                            if
                                UiMeasure.height hub (width - 2) + UiMeasure.height statuses (width - 2) + 2
                                <= height
                            then
                                statuses
                        ]
                    |> frame palette.Accent "◇ Galatea"
                    |> centered columns height width
                | Compact ->
                    let w = if columns >= 76 then columns / 2 else min 54 (columns - 2)
                    let inset = if columns >= 76 then 1 else 0

                    let messages =
                        [
                            if columns < 76 then
                                for spec in Option.toList (tiles |> List.tryItem form.focus |> Option.flatten) do
                                    for reason in Option.toList (form.failures.TryFind spec.Id) do
                                        yield coloredNote palette.Attention reason
                            yield! notice
                        ]

                    let noticeRows =
                        messages |> List.sumBy (fun row -> UiMeasure.height row (w - 2 - 2 * inset))

                    let visible = min 9 (max 1 (height - 2 - 2 * inset - noticeRows))
                    let first = Math.Clamp(form.focus - visible / 2, 0, 9 - visible)

                    let list =
                        Ui.vertical
                            [
                                for index in first .. first + visible - 1 do
                                    let name =
                                        tiles[index] |> Option.map tileName |> Option.defaultValue "Other / Custom"

                                    let badge = tiles[index] |> Option.map (badge index) |> Option.defaultValue ""

                                    let marker = if active index then "◆ " else "  "

                                    yield
                                        Ui.styled
                                            (color (if active index then palette.Accent else palette.Foreground))
                                            (marker + name + "  " + badge)
                                        |> bindTile index
                                        |> Ui.fixedHeight 1
                                yield! messages
                            ]
                        |> Ui.pad inset inset inset inset
                        |> frame palette.Hairline "◇ Galatea · Companions"

                    if columns >= 76 then
                        let preview =
                            match (tiles |> List.tryItem form.focus |> Option.flatten) with
                            | Some spec when (installed data spec).IsSome ->
                                let width, artHeight, caption = compactSlot palette columns height spec

                                Ui.vertical [ art form.focus width artHeight spec |> Ui.fill; caption ]
                                |> Ui.pad 1 1 0 1
                            | _ -> dossier (columns - w - 2)

                        Ui.horizontal [ list |> Ui.fixedWidth w; preview |> Ui.fill ] |> Ui.fill
                    else
                        centered columns height w list

            Ui.vertical [ wall |> Ui.fixedHeight height; footer ]
            |> Ui.bind (fun b ->
                b.Bind("m", fun () -> dispatch Msg.ChangeDisplay)
                b.Bind("c", fun () -> dispatch Msg.ChangeColor))
