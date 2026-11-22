module Galatea.App.ClientPathPickerTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private act action =
    ClientTransition.update (ClientEvent.Act action)

let private directory =
    Path.GetFullPath(Path.Combine(Path.GetTempPath(), "galatea-picker"))

let private entry parent name kind hidden =
    { name = name
      path = Path.Combine(parent, name)
      kind = kind
      hidden = hidden }

let private listing path entries =
    PathPickerReadResult.Directory(
        { directory = path
          entries = entries
          truncated = false },
        None
    )

let private read =
    function
    | [ ClientEffect.ReadPathPicker(id, work) ] -> id, work
    | effects -> failtestf "Expected a single browse effect, got %A" effects

let private reply result (state, effects) =
    let id, _ = read effects
    ClientTransition.update (ClientEvent.PathPickerRead(id, result)) state

let private stateOf (state: ClientSnapshot) =
    match state.panel.Value.state with
    | PanelState.PathPicker picker -> picker
    | _ -> failtest "Expected path picker"

let private input text state =
    act (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.SetFieldText(PanelField.PathFilter, text))) state
    |> fst

let private browse action = act (ClientAction.PathPicker action)
let private model = PanelField.Avatar AvatarSettingField.Model

let private openAvatar field state =
    let avatar, _ = act ClientAction.OpenAvatarSettings state
    act (ClientAction.BrowseSetting field) avatar

let private initial () = ClientState.create directory "main"

let tests =
    testList
        "Settings path picker"
        [ testList
              "unit"
              [ testCase "expand and collapse inline, drill, preserve history and clear forward history on a new visit"
                <| fun () ->
                    let assets = entry directory "assets" PathEntryKind.Directory false
                    let sub = entry assets.path "sub" PathEntryKind.Directory false
                    let sibling = entry directory "other" PathEntryKind.Directory false
                    let root = listing directory [ assets; sibling ]
                    let children = listing assets.path [ sub ]
                    let opened = openAvatar model (initial ()) |> reply (Ok root) |> fst

                    let expanded =
                        browse (PathPickerAction.Expand assets.path) opened
                        |> reply (Ok children)
                        |> fst

                    let picker = stateOf expanded
                    let rows = PathPicker.rows "sub" picker

                    Expect.equal (rows |> List.map _.entry) [ assets; sub ] "filter retains the visible ancestor"
                    Expect.equal picker.root.Value.directory directory "inline expansion retains the root"
                    Expect.isEmpty picker.back "expansion does not add history"

                    let collapsed, effects = browse (PathPickerAction.Collapse assets.path) expanded
                    Expect.isEmpty effects "collapse is local"
                    Expect.isEmpty (stateOf collapsed).expanded "collapse removes the subtree"

                    let child =
                        browse (PathPickerAction.Activate assets.path) collapsed
                        |> reply (Ok children)
                        |> fst

                    Expect.equal (stateOf child).root.Value.directory assets.path "drill changes root"
                    let back = browse PathPickerAction.Back child |> reply (Ok root) |> fst
                    let next = browse PathPickerAction.Forward back |> reply (Ok children) |> fst
                    Expect.equal (stateOf next).root.Value.directory assets.path "Forward revisits the child"

                    let parent = browse PathPickerAction.Parent next |> reply (Ok root) |> fst

                    Expect.equal
                        (parent.panel.Value.listSelections.TryFind PathPicker.listKey)
                        (Some assets.path)
                        "Parent highlights the folder just left"

                    let backInChild = browse PathPickerAction.Back parent |> reply (Ok children) |> fst

                    let openedSub =
                        browse (PathPickerAction.Activate sub.path) backInChild
                        |> reply (Ok(listing sub.path []))
                        |> fst

                    Expect.isEmpty (stateOf openedSub).forward "a new visit discards forward history"

                    let home = browse PathPickerAction.Home openedSub

                    Expect.equal
                        (read (snd home) |> snd)
                        PathPickerRead.Home
                        "Home uses the asynchronous filesystem owner"

                testCase "filter, dotfile override, file extension toggle, direct paths and stale replies"
                <| fun () ->
                    let hidden = entry directory ".secret.pmx" PathEntryKind.File true
                    let valid = entry directory "avatar.PMX" PathEntryKind.File false
                    let other = entry directory "image.png" PathEntryKind.File false
                    let link = entry directory "loop" PathEntryKind.LinkedDirectory false
                    let root = listing directory [ link; hidden; valid; other ]
                    let pending, effects = openAvatar model (initial ())
                    let id, _ = read effects

                    let ignored, sent =
                        ClientTransition.update (ClientEvent.PathPickerRead("obsolete", Ok root)) pending

                    Expect.isNone (stateOf ignored).root "stale result cannot change the root"
                    Expect.isEmpty sent "stale result emits no effects"

                    let opened =
                        ClientTransition.update (ClientEvent.PathPickerRead(id, Ok root)) pending |> fst

                    let rows filter state =
                        PathPicker.rows filter (stateOf state) |> List.map _.entry

                    Expect.equal (rows "" opened) [ link; valid ] "default file and dotfile filters"
                    Expect.equal (rows ".sec" opened) [ hidden ] "dot prefix reveals dotfiles"
                    Expect.equal (rows "AVATAR" opened) [ valid ] "filter ignores case"

                    Expect.equal
                        (browse (PathPickerAction.Expand link.path) opened |> snd)
                        []
                        "directory links cannot expand inline"

                    let toggled =
                        browse PathPickerAction.ToggleHidden opened
                        |> fst
                        |> browse PathPickerAction.ToggleAllFiles
                        |> fst

                    Expect.equal (rows "" toggled) [ link; hidden; valid; other ] "both toggles reveal extra rows"

                    let rejected, noSave = browse (PathPickerAction.Activate other.path) toggled
                    Expect.isSome rejected.panel.Value.notice "incompatible file has an explanation"
                    Expect.isEmpty noSave "incompatible file cannot save"

                    let direct = input "~/character.pmx" opened |> browse PathPickerAction.SubmitInput

                    Expect.equal
                        (snd direct |> read |> snd)
                        (PathPickerRead.Resolve("~/character.pmx", PathPickerKind.File [ ".pmx" ]))
                        "tilde paths go to the filesystem owner"

                    let afterError = direct |> reply (Error "Unreadable folder.") |> fst
                    Expect.equal (stateOf afterError).root.Value.directory directory "failed path preserves the listing"

                    Expect.equal
                        afterError.panel.Value.notice
                        (Some "Unreadable folder.")
                        "read failure shown in picker"

                    let cancelled, _ = act ClientAction.Escape (fst direct)
                    Expect.equal cancelled.panel.Value.name PanelKind.Settings "Esc restores originating tab"

                    let stale, effects =
                        direct
                        |> snd
                        |> read
                        |> fst
                        |> fun id ->
                            ClientTransition.update
                                (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected valid.path)))
                                cancelled

                    Expect.isEmpty effects "reply after dismissal cannot save"
                    Expect.isNone stale.preferencesPending "reply after dismissal leaves saved preferences alone"

                testCase "global path confirmations use the Config version and cancellation keeps its filter"
                <| fun () ->
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Settings) (initial ())
                    let field = PanelField.Default SettingField.AuthFile
                    let blocked, browseEffects = act (ClientAction.BrowseSetting field) opened
                    Expect.isEmpty browseEffects "browse requires a loaded settings version"
                    Expect.equal blocked.panel.Value.name PanelKind.Settings "Config remains open while loading"

                    Expect.equal
                        blocked.panel.Value.notice
                        (Some "Load configuration before choosing a default path.")
                        "the unloaded setting reports a clear notice"

                    let config =
                        match effects with
                        | [ ClientEffect.Send(Request.Settings(id, SettingsRequest.Get None)) ] ->
                            ClientTransition.update
                                (ClientEvent.Received(Notification.Settings(id, SettingsFixtures.defaults)))
                                blocked
                            |> fst
                        | _ -> failtestf "Expected a Config read, got %A" effects

                    let filter = PanelAction.SetFieldText(PanelField.SettingsFilter, "auth")

                    let filtered =
                        act (ClientAction.UpdatePanel(PanelOwner.Active, filter)) config |> fst

                    let path = Path.Combine(directory, "credentials.json")

                    let select =
                        act (ClientAction.BrowseSetting field) filtered
                        |> reply (Ok(listing directory []))
                        |> fst
                        |> input path
                        |> browse PathPickerAction.SubmitInput

                    let cancelled, _ = act ClientAction.Escape (fst select)

                    Expect.equal
                        (ClientEditors.pageText cancelled.panel.Value PanelField.SettingsFilter "")
                        "auth"
                        "cancellation restores Config's filter"

                    let confirmed, effects = select |> reply (Ok(PathPickerReadResult.Selected path))
                    Expect.equal confirmed.panel.Value.name PanelKind.Settings "a global selection returns to Config"

                    match effects with
                    | [ ClientEffect.Send(Request.Settings(_,
                                                           SettingsRequest.SetDefaults(version,
                                                                                       [ SettingEdit.AuthFile value ]))) ] ->
                        Expect.equal
                            version
                            SettingsFixtures.defaults.version
                            "uses the version read when opening the picker"

                        Expect.equal value (Some path) "confirmed path goes to the existing global setting"
                    | _ -> failtestf "Expected a versioned global path edit, got %A" effects

                testCase
                    "folder previews filter without confirming and folder confirmation applies to the owning setting"
                <| fun () ->
                    let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) (initial ())
                    let workdir = PanelField.Session SettingField.Workdir
                    let folder = Path.Combine(directory, "workspace")

                    let opened =
                        let entries =
                            [ entry folder "assets" PathEntryKind.Directory false
                              entry folder "model.pmx" PathEntryKind.File false ]

                        act (ClientAction.BrowseSetting workdir) config
                        |> reply (Ok(listing folder entries))
                        |> fst

                    let names query =
                        PathPicker.rows query (stateOf opened) |> List.map (fun row -> row.entry.name)

                    Expect.equal (names "") [ "assets"; "model.pmx" ] "folder fields show files as previews"
                    Expect.equal (names "PMX") [ "model.pmx" ] "filter matches preview files"
                    Expect.equal (names "asset") [ "assets" ] "filter matches folders"

                    let preview, effects =
                        browse (PathPickerAction.Activate(Path.Combine(folder, "model.pmx"))) opened

                    Expect.isEmpty effects "a preview cannot select a file"

                    Expect.isTrue
                        (preview.panel.Value.notice
                         |> Option.exists (fun text -> text.Contains("Select this folder")))
                        "preview activation explains folder confirmation"

                    Expect.isEmpty (browse PathPickerAction.Clear opened |> snd) "working directory cannot be cleared"

                    let selected, _ =
                        browse PathPickerAction.SelectFolder opened
                        |> reply (Ok(PathPickerReadResult.Selected folder))

                    Expect.equal
                        (ClientState.conversation selected).workdir
                        folder
                        "working directory goes through Session binding"

                    Expect.equal selected.panel.Value.name PanelKind.Settings "confirmation returns to Config"

                    Expect.equal
                        (selected.panel.Value.listSelections.TryFind
                            { panel = PanelKind.Settings
                              slot = PanelListSlot.SettingsFields })
                        (Some workdir.key)
                        "confirmation returns to the same row"

                testCase "motion shortcut and clear use the owning setting"
                <| fun () ->
                    for field, kind in
                        [ PanelField.Default SettingField.AuthFile, PathPickerKind.File [ ".json" ]
                          PanelField.Default SettingField.LocalRoot, PathPickerKind.Folder
                          model, PathPickerKind.File [ ".pmx" ]
                          PanelField.Avatar AvatarSettingField.Motion, PathPickerKind.File [ ".vmd"; ".json" ] ] do
                        Expect.equal
                            (PathPickerTarget.tryCreate field |> Option.map _.kind)
                            (Some kind)
                            "other targets are typed"

                    for field in [ AvatarSettingField.Layout; AvatarSettingField.Display ] do
                        Expect.isNone
                            (PathPickerTarget.tryCreate (PanelField.Avatar field))
                            "closed choice has no picker"

                    let path = Path.Combine(directory, "avatar.pmx")

                    let configured, effects =
                        openAvatar model (initial ()) |> reply (Ok(PathPickerReadResult.Selected path))

                    let id =
                        match effects with
                        | [ ClientEffect.SavePreferences(id, _) ] -> id
                        | _ -> failtest "Expected a preference save"

                    let configured =
                        ClientTransition.update (ClientEvent.PreferencesSaved(id, Ok())) configured
                        |> fst

                    let motion = PanelField.Avatar AvatarSettingField.Motion

                    let ready = openAvatar motion configured |> reply (Ok(listing directory [])) |> fst

                    let authored, effects = browse PathPickerAction.Authored ready

                    match effects with
                    | [ ClientEffect.SavePreferences(id, prefs) ] ->
                        Expect.equal
                            (prefs.avatar |> Option.bind _.Motion)
                            (Some "authored")
                            "authored shortcut persists PMX physics"

                        let next =
                            ClientTransition.update (ClientEvent.PreferencesSaved(id, Ok())) authored |> fst

                        let reading, _ = openAvatar motion next

                        match browse PathPickerAction.Clear reading |> snd with
                        | [ ClientEffect.SavePreferences(_, prefs) ] ->
                            Expect.isNone prefs.avatar.Value.Motion "Clear switches motion off"
                        | _ -> failtest "Expected clearing motion to save"
                    | _ -> failtest "Expected authored motion to save"

                testCase "navigation from an empty listing restores tree focus when the filter is empty"
                <| fun () ->
                    let child = entry directory "empty" PathEntryKind.Directory false
                    let populated = Ok(listing directory [ child ])
                    let empty = Ok(listing child.path [])
                    let ready = openAvatar model (initial ()) |> reply populated |> fst

                    let emptyState =
                        browse (PathPickerAction.Activate child.path) ready |> reply empty |> fst

                    let parentState =
                        browse PathPickerAction.Parent emptyState |> reply populated |> fst

                    let withForward = browse PathPickerAction.Back parentState |> reply empty |> fst
                    let field = PanelControlKey.entry PanelKind.PathPicker PanelField.PathFilter

                    let focusFilter state =
                        let terminal = state.interaction.terminal

                        ClientTransition.commitTerminal
                            { terminal with
                                FocusedKey = field
                                FocusedRegion = FocusRegion.Panel.key }
                            state

                    for action, state in
                        [ PathPickerAction.Back, emptyState
                          PathPickerAction.Forward, withForward
                          PathPickerAction.Parent, emptyState
                          PathPickerAction.Home, emptyState ] do
                        let next = browse action (focusFilter state) |> reply populated |> fst

                        Expect.equal
                            next.focusOrigin.key
                            (Some PathPicker.listKey.terminalKey)
                            "focus returns to the tree"

                    let busy, _ = browse PathPickerAction.Home emptyState
                    let covered = ClientPanels.cover busy |> ClientPanels.pop
                    Expect.isNone (stateOf covered).reading "returning to a covered picker releases the canceled read" ]
          testList
              "integration"
              [ testCase "directory reads honor starting paths, bounds, links and direct entry"
                <| fun () ->
                    let root = Directory.CreateTempSubdirectory("galatea-picker-")

                    try
                        let assets =
                            Directory.CreateDirectory(Path.Combine(root.FullName, "assets")).FullName

                        let model = Path.Combine(assets, "model.pmx")
                        let kind = PathPickerKind.File [ ".pmx" ]
                        File.WriteAllText(model, "")

                        let read command =
                            PathPickerIO.read command CancellationToken.None

                        match read (PathPickerRead.Start(kind, model, None, root.FullName)) with
                        | Ok(PathPickerReadResult.Directory(listing, Some highlight)) ->
                            Expect.equal listing.directory assets "existing model starts in its parent"
                            Expect.equal highlight model "existing model highlighted"
                        | result -> failtestf "Unexpected initial browse result %A" result

                        match read (PathPickerRead.Start(PathPickerKind.Folder, "", Some model, root.FullName)) with
                        | Ok(PathPickerReadResult.Directory(listing, None)) ->
                            Expect.equal listing.directory assets "secondary assets fall back to the model's parent"
                        | result -> failtestf "Unexpected secondary asset result %A" result

                        Expect.equal
                            (read (PathPickerRead.Resolve(model, kind)))
                            (Ok(PathPickerReadResult.Selected model))
                            "direct file entry resolves to a typed selection"

                        match read (PathPickerRead.Resolve(model, PathPickerKind.Folder)) with
                        | Error _ -> ()
                        | result -> failtestf "Folder target resolved a file %A" result

                        match read (PathPickerRead.List(Path.Combine(assets, "absent"))) with
                        | Error _ -> ()
                        | result -> failtestf "Missing directory succeeded %A" result

                        if OperatingSystem.IsLinux() then
                            Directory.CreateSymbolicLink(Path.Combine(assets, "loop"), assets) |> ignore
                            let dangling = Path.Combine(assets, "dangling.pmx")
                            let unreadable = Path.Combine(assets, "unreadable.pmx")
                            let validLink = Path.Combine(assets, "valid.pmx")
                            File.CreateSymbolicLink(dangling, "missing.pmx") |> ignore
                            File.CreateSymbolicLink(unreadable, "unreadable.pmx") |> ignore
                            File.CreateSymbolicLink(validLink, "model.pmx") |> ignore

                            match read (PathPickerRead.List assets) with
                            | Ok(PathPickerReadResult.Directory(listing, _)) ->
                                Expect.equal
                                    listing.entries.Head.kind
                                    PathEntryKind.LinkedDirectory
                                    "links are marked and sorted before files"

                                Expect.equal
                                    (listing.entries |> List.map _.name)
                                    [ "loop"; "model.pmx"; "valid.pmx" ]
                                    "dangling links and an I/O failure on one entry leave other rows intact"
                            | result -> failtestf "Unexpected symlink browse result %A" result

                            for path in [ dangling; unreadable ] do
                                match read (PathPickerRead.Resolve(path, kind)) with
                                | Error _ -> ()
                                | result -> failtestf "Invalid link resolved to a selection %A" result

                            Expect.equal
                                (read (PathPickerRead.Resolve(validLink, kind)))
                                (Ok(PathPickerReadResult.Selected validLink))
                                "a live file link is selectable"
                        else
                            let mixedCase = Path.Combine(assets, "MODEL.PMX")

                            match read (PathPickerRead.Start(kind, mixedCase, None, root.FullName)) with
                            | Ok(PathPickerReadResult.Directory(listing, Some highlighted)) ->
                                Expect.equal
                                    (listing.entries |> List.map _.path)
                                    [ model ]
                                    "no alternate-case duplicate"

                                Expect.equal highlighted model "highlight uses the enumerated path"
                            | result -> failtestf "Mixed-case path did not highlight the model %A" result

                        let crowded =
                            Directory.CreateDirectory(Path.Combine(root.FullName, "crowded")).FullName

                        for index in 0 .. PathPicker.maximumEntries do
                            File.WriteAllText(Path.Combine(crowded, string<int> index + ".txt"), "")

                        match read (PathPickerRead.List crowded) with
                        | Ok(PathPickerReadResult.Directory(listing, _)) ->
                            Expect.isTrue listing.truncated "oversize listing is marked"
                            Expect.equal listing.entries.Length PathPicker.maximumEntries "read stays bounded"
                        | result -> failtestf "Unexpected bounded listing %A" result
                    finally
                        root.Delete true

                testSequenced (
                    testCase "home shorthands normalize a trailing separator before Parent navigation"
                    <| fun () ->
                        if not (OperatingSystem.IsWindows()) then
                            let root = Directory.CreateTempSubdirectory("galatea-picker-home-")
                            let saved = Environment.GetEnvironmentVariable "HOME"

                            try
                                let home = Directory.CreateDirectory(Path.Combine(root.FullName, "home")).FullName
                                Environment.SetEnvironmentVariable("HOME", home + "/")

                                Expect.equal
                                    (Environment.GetFolderPath Environment.SpecialFolder.UserProfile)
                                    (home + "/")
                                    "fixture sets HOME with a trailing separator"

                                for request in
                                    [ PathPickerRead.Home
                                      for input in [ "~"; "~/"; "~\\" ] do
                                          PathPickerRead.Resolve(input, PathPickerKind.Folder) ] do
                                    match PathPickerIO.read request CancellationToken.None with
                                    | Ok(PathPickerReadResult.Directory(listing, _)) ->
                                        Expect.equal
                                            listing.directory
                                            home
                                            "all home spellings normalize to the same path"

                                        Expect.equal
                                            (Path.GetDirectoryName listing.directory)
                                            root.FullName
                                            "Parent leaves the home directory"
                                    | result -> failtestf "Could not read home %A" result
                            finally
                                Environment.SetEnvironmentVariable("HOME", saved)
                                root.Delete true
                )

                testCaseTask "Inspector focus moves between tabs, Filter, and settings rows"
                <| fun () ->
                    task {
                        use peer = new Galatea.App.ClientConnectionFixture()
                        use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        let presentation = TestPresentation(width = 80, height = 24)

                        let shown value =
                            presentation.WaitFor(value, lifetime.Token)

                        let key kind =
                            PanelControlKey.list kind PanelListSlot.SettingsFields

                        let running =
                            TerminalClient.runWith
                                presentation.Device
                                presentation.Attach
                                (fun _ -> Ok())
                                directory
                                "main"
                                peer.Connection
                                lifetime.Token

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! shown "Message Galatea"
                                        presentation.Push "/Status\r"
                                        do! shown "◂Status▸"

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                PanelControlKey.button
                                                    PanelKind.Status
                                                    (PanelButton.Tab PanelKind.Status),
                                                lifetime.Token
                                            )

                                        presentation.Push "\u001b[C"
                                        do! shown "◂Config▸"

                                        let activeTab =
                                            PanelControlKey.button
                                                PanelKind.Settings
                                                (PanelButton.Tab PanelKind.Settings)

                                        let filter = PanelControlKey.entry PanelKind.Settings PanelField.SettingsFilter
                                        do! presentation.WaitForFocusedMetric(filter, lifetime.Token)
                                        presentation.Push "\u001b[A"
                                        do! presentation.WaitForFocusedMetric(activeTab, lifetime.Token)
                                        presentation.Push "\u001b[B\u001b[B"
                                        do! presentation.WaitForFocusedMetric(key PanelKind.Settings, lifetime.Token)
                                        do! shown "Session"
                                        do! shown "Global · config.json"

                                        let! listBounds =
                                            presentation.WaitForBounds(key PanelKind.Settings, lifetime.Token)

                                        let x, y = listBounds.X + 1, listBounds.Y + 1
                                        presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                                        do! presentation.WaitForFocusedMetric(key PanelKind.Settings, lifetime.Token)

                                        Expect.stringStarts
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "Model"
                                            "clicking a heading leaves the selected row alone"

                                        presentation.Push "\u001b[B\u001b[B\u001b[B\u001b[B"

                                        let! moved =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () ->
                                                    presentation.FocusedListItem
                                                    |> Option.exists (fun row ->
                                                        row.StartsWith("Provider", StringComparison.Ordinal))),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue
                                            moved
                                            ("Down skips Global header. Screen:\n" + presentation.Screen)

                                        presentation.Push "\u001b[A"

                                        let! movedBack =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () ->
                                                    presentation.FocusedListItem
                                                    |> Option.exists (fun row ->
                                                        row.StartsWith("Allowed tools", StringComparison.Ordinal))),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue
                                            movedBack
                                            ("Up skips Global header. Screen:\n" + presentation.Screen)

                                        presentation.Push "\u001b[A\r"
                                        do! shown "Choose Working directory"
                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedMetric(key PanelKind.Settings, lifetime.Token)

                                        Expect.stringStarts
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "Working directory"
                                            "cancel returns to the same row"

                                        presentation.Push "\u001b[1;3C"

                                        do! shown "◂Status▸"
                                        presentation.Push "\u001b[D"
                                        do! presentation.WaitForFocusedMetric(filter, lifetime.Token)
                                        presentation.Push "provider\u001b[B"
                                        do! presentation.WaitForFocusedMetric(key PanelKind.Settings, lifetime.Token)
                                        do! shown "Provider"
                                        presentation.Push "\r\u001b[A"
                                        do! presentation.WaitForFocusedMetric(filter, lifetime.Token)

                                        Expect.isFalse
                                            (presentation.ScreenContains "Edit · Provider")
                                            "Enter leaves the closed choice selected"

                                        presentation.Push "\u001b"
                                        do! shown "Working directory"
                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedRegion("composer", lifetime.Token)
                                        presentation.Push "\u0010Avatar\r"
                                        do! presentation.WaitForFocusedMetric(key PanelKind.Settings, lifetime.Token)
                                        do! shown "Disabled · Press Enter on Model"
                                        presentation.Push "\r"
                                        do! shown "Choose Model"
                                    })
                                (fun () ->
                                    task {
                                        lifetime.Cancel()
                                        do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                    })
                    } ] ]
