module Galatea.App.ClientPathPickerTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalTestFixture
open Galatea.App.ClientTestFixture
open System.Collections.Generic

let private directory =
    Path.GetFullPath(Path.Combine(Path.GetTempPath(), "galatea-picker"))

let private entry parent name kind hidden =
    {
        name = name
        path = Path.Combine(parent, name)
        kind = kind
        hidden = hidden
    }

let private listing path entries =
    PathPickerReadResult.Directory(
        {
            directory = path
            entries = entries
            truncated = false
        },
        None
    )

let private read =
    function
    | [ ClientEffect.ReadPathPicker(id, work) ] -> id, work
    | effects -> failtestf "Expected a single browse effect, got %O" effects

let private reply result (state, effects) =
    let id, _ = read effects
    ClientTransition.update 0L (ClientEvent.PathPickerRead(id, result)) state

let private stateOf (state: ClientSnapshot) =
    match state.panel.Value.state with
    | PanelPage.PathPicker picker -> picker
    | _ -> failtest "Expected path picker"

let private input text state =
    act (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.PathFilter, text))) state
    |> fst

let private browse action (state: ClientSnapshot) =
    act (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.PathPicker action)) state

let private model = FormField.Avatar AvatarSettingField.Model

let private openAvatar field state =
    let avatar, _ = act (ClientAction.OpenAvatarSettings AvatarSettingField.Model) state
    act (ClientAction.BrowseSetting field) avatar

let private initial () = ClientState.create directory "main"

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "local completion stops enumerating at the visit bound before sorting"
                <| fun () ->
                    let mutable visits = 0

                    let entries _ =
                        seq {
                            for index in 5_000..-1..0 do
                                visits <- visits + 1

                                if visits > 5_000 then
                                    failtest "enumeration exceeded the visit budget"

                                yield Path.Combine(directory, $"file-{index:D5}")
                        }

                    let found = LocalPaths.findUnder entries directory "file" CancellationToken.None
                    Expect.equal visits 5_000 "enumeration is bounded before sorting"
                    Expect.equal found.Length 50 "result limit is preserved"
                    Expect.equal found.Head "file-00001" "bounded entries are sorted deterministically"
                testCase "expand and collapse inline, drill, preserve history and clear forward history on a new visit"
                <| fun () ->
                    let assets = entry directory "assets" PathEntryKind.Directory false
                    let sub = entry assets.path "sub" PathEntryKind.Directory false
                    let sibling = entry directory "other" PathEntryKind.Directory false
                    let root = listing directory [ assets; sibling ]
                    let children = listing assets.path [ sub ]
                    let opened = openAvatar model (initial ()) |> reply (Ok root) |> fst

                    Expect.equal
                        (PathPicker.tree "" (stateOf opened) |> List.head)
                        PathTreeItem.Parent
                        "parent leads the tree"

                    Expect.equal
                        ((stateOf opened).selectedPath)
                        (Some assets.path)
                        "a populated directory initially selects its first real entry"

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
                        ((stateOf parent).selectedPath)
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
                        ClientTransition.update 0L (ClientEvent.PathPickerRead("obsolete", Ok root)) pending

                    Expect.isNone (stateOf ignored).root "stale result cannot change the root"
                    Expect.isEmpty sent "stale result emits no effects"

                    let opened =
                        ClientTransition.update 0L (ClientEvent.PathPickerRead(id, Ok root)) pending
                        |> fst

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
                    Expect.isSome (stateOf rejected).notice "incompatible file has an explanation"
                    Expect.isEmpty noSave "incompatible file cannot save"

                    let direct = input "~/character.pmx" opened |> browse PathPickerAction.SubmitInput

                    Expect.equal
                        (snd direct |> read |> snd)
                        (PathPickerRead.Resolve("~/character.pmx", PathPickerKind.File [ ".pmx" ]))
                        "tilde paths go to the filesystem owner"

                    let afterError = direct |> reply (Error "Unreadable folder.") |> fst
                    Expect.equal (stateOf afterError).root.Value.directory directory "failed path preserves the listing"

                    Expect.equal (stateOf afterError).notice (Some "Unreadable folder.") "read failure shown in picker"

                    let cleared, _ = act ClientAction.Escape (fst direct)
                    Expect.equal cleared.panel.Value.name PanelKind.PathPicker "first Escape clears path input"
                    Expect.isNone (stateOf cleared).reading "clearing cancels the pending path jump"
                    let cancelled, _ = act ClientAction.Escape cleared
                    Expect.equal cancelled.panel.Value.name PanelKind.Settings "Esc restores originating tab"

                    let stale, effects =
                        direct
                        |> snd
                        |> read
                        |> fst
                        |> fun id ->
                            ClientTransition.update
                                0L
                                (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected valid.path)))
                                cancelled

                    Expect.isEmpty effects "reply after dismissal cannot save"
                    Expect.isNone stale.preferencesPending "reply after dismissal leaves saved preferences alone"

                testCase "provider path confirmations preserve the draft and save with its Config version"
                <| fun () ->
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Settings) (initial ())

                    let id =
                        match effects with
                        | [ ClientEffect.ReloadThemes; ClientEffect.Send(Request.Settings(id, SettingsRequest.Get None)) ] ->
                            id
                        | _ -> failtestf "Expected Config read, got %O" effects

                    let config =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.defaults))))
                            opened
                        |> fst

                    let field = FormField.Detail(ConfigFieldId.Provider ProviderField.AuthFile)

                    let editing =
                        act (ClientAction.Detail(DetailAction.Open(SettingsDetail.Provider(Some "openai")))) config
                        |> fst
                        |> act (
                            ClientAction.UpdatePanel(
                                PanelAction.SetFieldText(
                                    FormField.Detail(ConfigFieldId.Provider ProviderField.Kind),
                                    "chatgpt"
                                )
                            )
                        )
                        |> fst

                    let path = Path.Combine(directory, "credentials.json")

                    let select =
                        act (ClientAction.BrowseSetting field) editing
                        |> reply (Ok(listing directory []))
                        |> fst
                        |> input path
                        |> browse PathPickerAction.SubmitInput

                    let cleared, _ = act ClientAction.Escape (fst select)
                    let cancelled, _ = act ClientAction.Escape cleared

                    Expect.equal
                        cancelled.panel.Value.name
                        PanelKind.SettingsDetail
                        "cancellation restores the provider form"

                    Expect.equal
                        (DetailForms.read cancelled.panel.Value (ConfigFieldId.Provider ProviderField.AuthFile))
                        ""
                        "cancellation preserves the original draft"

                    let confirmed, effects = select |> reply (Ok(PathPickerReadResult.Selected path))

                    Expect.equal
                        confirmed.panel.Value.name
                        PanelKind.SettingsDetail
                        "confirmation returns to the provider form"

                    Expect.isEmpty effects "browsing only edits the draft"

                    Expect.equal
                        (DetailForms.read confirmed.panel.Value (ConfigFieldId.Provider ProviderField.AuthFile))
                        path
                        "chosen path fills the form"

                    let _, saves = act (ClientAction.Detail DetailAction.Save) confirmed

                    match saves with
                    | [ ClientEffect.Send(Request.Settings(_,
                                                           SettingsRequest.Update(version,
                                                                                  [ ConfigurationSection.Providers(Some providers) ]))) ] ->
                        Expect.equal version SettingsFixtures.defaults.version "save uses the form's Config version"
                        Expect.equal providers["openai"].auth_file (Some path) "confirmed path is saved"
                    | _ -> failtestf "Expected versioned provider save, got %O" saves

                testCase
                    "folder previews filter without confirming and folder confirmation applies to the owning setting"
                <| fun () ->
                    let draft =
                        initial ()
                        |> ClientConversations.change
                            "main"
                            (ConversationState.setup
                                { SessionSetup.empty with
                                    worktree = Some true
                                })

                    let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) draft
                    let workdir = FormField.Session SettingField.Workdir
                    let folder = Path.Combine(directory, "workspace")

                    let opened =
                        let entries =
                            [
                                entry folder "assets" PathEntryKind.Directory false
                                entry folder "model.pmx" PathEntryKind.File false
                            ]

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
                        ((stateOf preview).notice
                         |> Option.exists (fun text -> text.Contains("Select this folder")))
                        "preview activation explains folder confirmation"

                    Expect.isEmpty (browse PathPickerAction.Clear opened |> snd) "working directory cannot be cleared"

                    let selected, _ =
                        browse PathPickerAction.SelectFolder opened
                        |> reply (Ok(PathPickerReadResult.Selected folder))

                    Expect.equal
                        ((ClientState.conversation selected).Workdir(selected.sessions))
                        folder
                        "working directory goes through Session binding"

                    Expect.equal selected.panel.Value.name PanelKind.Settings "confirmation returns to Config"

                    Expect.equal
                        (ClientTestFixture.Config.settingsSelection selected.panel.Value)
                        (Some workdir.key)
                        "confirmation returns to the same row"

                    let submitted, effects =
                        ClientDrafts.beginMessage "main" "m" "hello" MessageOrigin.Composer selected

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Message message as request) ->
                                match message.target with
                                | MessageTarget.Selector("main", setup) ->
                                    Expect.equal (setup.workdir |> Option.map _.value) (Some folder) "chosen directory"
                                    Expect.equal setup.worktree (Some true) "worktree survives the directory change"
                                    Some request
                                | other -> failtestf "Expected draft selector, got %O" other
                            | _ -> None)

                    let unknown, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply("m", HostReply.Renamed "s")))
                            submitted

                    let _, retry = act (ClientAction.RetryPending "m") unknown
                    Expect.contains retry (ClientEffect.Send request) "retry resends the original worktree request"

                testCase "Model picker clears the configured avatar before its directory loads"
                <| fun () ->
                    for field, kind in
                        [
                            FormField.Detail(ConfigFieldId.Provider ProviderField.AuthFile),
                            PathPickerKind.File [ ".json" ]
                            model, PathPickerKind.File [ ".pmx" ]
                        ] do
                        Expect.equal
                            (PathPickerLaunch.tryCreate field |> Option.map _.kind)
                            (Some kind)
                            "other targets are typed"

                    Expect.isNone
                        (PathPickerLaunch.tryCreate (FormField.Avatar AvatarSettingField.Display))
                        "the display choice has no picker"

                    let path = Path.Combine(directory, "avatar.pmx")

                    let configured, effects =
                        openAvatar model (initial ()) |> reply (Ok(PathPickerReadResult.Selected path))

                    let id =
                        match effects with
                        | [ ClientEffect.SavePreferences(id, _) ] -> id
                        | _ -> failtest "Expected a preference save"

                    let configured =
                        ClientTransition.update
                            0L
                            (ClientEvent.PreferencesSaved(id, Ok configured.preferencesPending.Value.preferences))
                            configured
                        |> fst

                    let reading, _ = openAvatar model configured
                    let cleared, effects = browse PathPickerAction.Clear reading

                    match effects with
                    | [ ClientEffect.SavePreferences(_, prefs) ] ->
                        Expect.isNone prefs.avatar "Clear disables the avatar"

                        Expect.equal
                            (cleared.panel |> Option.map _.name)
                            (Some PanelKind.Settings)
                            "Clear returns to Config"
                    | _ -> failtest "Expected clearing Model to save"

                testCase "a pending preference save keeps a selected PMX path in its picker"
                <| fun () ->
                    let picker, read = openAvatar model (initial ())
                    let saving, _ = act (ClientAction.OpenThemePicker(Some "light")) picker
                    let path = Path.Combine(directory, "avatar.pmx")

                    let rejected, effects =
                        reply (Ok(PathPickerReadResult.Selected path)) (saving, read)

                    Expect.isEmpty effects "the selected path does not start a competing save"
                    Expect.equal rejected.preferencesPending saving.preferencesPending "the existing save stays pending"
                    Expect.equal rejected.panel.Value.scope picker.panel.Value.scope "the picker stays open"

                    Expect.equal
                        (stateOf rejected).notice
                        (Some "Model path not applied. Retry after the current save.")
                        "visible refusal"

                testCase "empty directories retain a parent row and a root without rows can regain tree focus"
                <| fun () ->
                    let child = entry directory "empty" PathEntryKind.Directory false
                    let populated = Ok(listing directory [ child ])
                    let empty = Ok(listing child.path [])
                    let root = Path.GetPathRoot directory |> nonNull
                    let ready = openAvatar model (initial ()) |> reply populated |> fst

                    let emptyState =
                        browse (PathPickerAction.Activate child.path) ready |> reply empty |> fst

                    let picker = stateOf emptyState
                    Expect.equal (PathPicker.tree "" picker) [ PathTreeItem.Parent ] "empty folders offer ../"
                    Expect.isEmpty (PathPicker.tree "nomatch" picker) "a name filter hides the parent shortcut"

                    Expect.equal
                        ((stateOf emptyState).selectedPath)
                        (Some(PathPicker.treeKey PathTreeItem.Parent))
                        "the parent row is initially selected when there are no real entries"

                    let parent = browse PathPickerAction.Parent emptyState

                    Expect.equal
                        (read (snd parent) |> snd)
                        (PathPickerRead.List directory)
                        "parent requests the containing directory"

                    let atRoot = openAvatar model (initial ()) |> reply (Ok(listing root [])) |> fst
                    Expect.isEmpty (PathPicker.tree "" (stateOf atRoot)) "filesystem roots have no parent row"

                    let filter = PanelKeys.entry PanelKind.PathPicker FormField.PathFilter

                    let focused =
                        ClientTransition.commitTerminal
                            { atRoot.interaction.terminal with
                                FocusedKey = atRoot.panel.Value.ControlKey filter
                                FocusedRegion = FocusRegion.Panel.key
                            }
                            atRoot

                    let next = browse PathPickerAction.Home focused |> reply populated |> fst

                    Expect.equal
                        next.focusOrigin.key
                        (Some(next.panel.Value.ControlKey(PathPicker.listKey.terminalKey)))
                        "focus returns to the tree"

                    let busy, _ = browse PathPickerAction.Home emptyState
                    let covered = PanelRouter.cover busy |> PanelRouter.pop
                    Expect.isNone (stateOf covered).reading "returning to a covered picker releases the canceled read"

                testCase "uncovering an interrupted initial read reopens the same setting and fallback"
                <| fun () ->
                    let path = Path.Combine(directory, "avatar.pmx")

                    let configured =
                        { initial () with
                            preferences =
                                { ClientPreferences.defaults with
                                    avatar = Some(AvatarSettingFields.defaultsForModel path)
                                }
                        }

                    let loading, effects = openAvatar model configured
                    let original = read effects |> snd

                    Expect.equal
                        original
                        (PathPickerRead.Start(PathPickerKind.File [ ".pmx" ], path, directory))
                        "configured path and fallback"

                    let covered, _ = act (ClientAction.OpenPanel PanelKind.Notice) loading
                    let _, replay = act ClientAction.ClosePanel covered
                    Expect.equal (read replay |> snd) original "resume replays Start"

                testCase "folder and Model actions stay on one row at compact and standard widths"
                <| fun () ->
                    let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) (initial ())
                    let workdir = FormField.Session SettingField.Workdir

                    let options =
                        AvatarSettingFields.defaultsForModel (Path.Combine(directory, "avatar.pmx"))

                    let configured =
                        { initial () with
                            preferences =
                                { ClientPreferences.defaults with
                                    avatar = Some options
                                }
                        }

                    let geometry width (state: ClientSnapshot) buttons =
                        let panel = state.panel |> Option.get

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = width
                                Height = 22
                            }

                        let view =
                            ClientTestFixture.renderPanel
                                ignore
                                (TerminalTheme.createForBackground None)
                                None
                                state
                                panel
                                width
                                bounds.Height

                        let layout = UiLayout.arrange UiViewState.Empty "" view bounds bounds

                        [
                            for button in buttons do
                                let key = PanelKeys.button PanelKind.PathPicker button

                                let control =
                                    UiLayout.tryFind
                                        (fun node -> Galatea.App.TerminalTestFixture.matchesMetric key node.Element.Key)
                                        layout
                                    |> Option.get

                                Expect.equal control.Clip control.Bounds "action fits inside the drawer"
                                Expect.isGreaterThan control.Bounds.Width 0 "action remains reachable"
                                yield control.Bounds
                        ]

                    for opened, buttons in
                        [
                            act (ClientAction.BrowseSetting workdir) config,
                            [ "path-home"; "path-select-folder"; "path-hidden" ]
                            openAvatar model configured, [ "path-home"; "path-clear"; "path-hidden"; "path-all-files" ]
                        ] do
                        let loaded, _ = opened |> reply (Ok(listing directory []))

                        for width in [ 36; 76 ] do
                            let loading = geometry width (fst opened) buttons
                            let ready = geometry width loaded buttons
                            Expect.equal (loading |> List.map _.Y |> Set.ofList |> Set.count) 1 "one action bar"
                            Expect.equal ready loading "loading and enabled controls have the same bounds"
            ]
        testList
            "integration"
            [
                testCase "directory reads honor starting paths, bounds, links and direct entry"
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

                        match read (PathPickerRead.Start(kind, model, root.FullName)) with
                        | Ok(PathPickerReadResult.Directory(listing, Some highlight)) ->
                            Expect.equal listing.directory assets "existing model starts in its parent"
                            Expect.equal highlight model "existing model highlighted"
                        | result -> failtestf "Unexpected initial browse result %O" result

                        match read (PathPickerRead.Start(PathPickerKind.Folder, "", root.FullName)) with
                        | Ok(PathPickerReadResult.Directory(listing, None)) ->
                            Expect.equal listing.directory root.FullName "unset paths start in the working directory"
                        | result -> failtestf "Unexpected unset path result %O" result

                        Expect.equal
                            (read (PathPickerRead.Resolve(model, kind)))
                            (Ok(PathPickerReadResult.Selected model))
                            "direct file entry resolves to a typed selection"

                        match read (PathPickerRead.Resolve(model, PathPickerKind.Folder)) with
                        | Error _ -> ()
                        | result -> failtestf "Folder target resolved a file %O" result

                        match read (PathPickerRead.List(Path.Combine(assets, "absent"))) with
                        | Error _ -> ()
                        | result -> failtestf "Missing directory succeeded %O" result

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
                            | result -> failtestf "Unexpected symlink browse result %O" result

                            for path in [ dangling; unreadable ] do
                                match read (PathPickerRead.Resolve(path, kind)) with
                                | Error _ -> ()
                                | result -> failtestf "Invalid link resolved to a selection %O" result

                            Expect.equal
                                (read (PathPickerRead.Resolve(validLink, kind)))
                                (Ok(PathPickerReadResult.Selected validLink))
                                "a live file link is selectable"
                        else
                            let mixedCase = Path.Combine(assets, "MODEL.PMX")

                            match read (PathPickerRead.Start(kind, mixedCase, root.FullName)) with
                            | Ok(PathPickerReadResult.Directory(listing, Some highlighted)) ->
                                Expect.equal
                                    (listing.entries |> List.map _.path)
                                    [ model ]
                                    "no alternate-case duplicate"

                                Expect.equal highlighted model "highlight uses the enumerated path"
                            | result -> failtestf "Mixed-case path did not highlight the model %O" result

                        let crowded =
                            Directory.CreateDirectory(Path.Combine(root.FullName, "crowded")).FullName

                        for index in 0 .. PathPicker.maximumEntries do
                            File.WriteAllText(Path.Combine(crowded, string<int> index + ".txt"), "")

                        match read (PathPickerRead.List crowded) with
                        | Ok(PathPickerReadResult.Directory(listing, _)) ->
                            Expect.isTrue listing.truncated "oversize listing is marked"
                            Expect.equal listing.entries.Length PathPicker.maximumEntries "read stays bounded"
                        | result -> failtestf "Unexpected bounded listing %O" result
                    finally
                        root.Delete true

                testSequenced (
                    testCase "home shorthands normalize a trailing separator before Parent navigation"
                    <| fun () ->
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
                                [
                                    PathPickerRead.Home
                                    for input in [ "~"; "~/" ] do
                                        PathPickerRead.Resolve(input, PathPickerKind.Folder)
                                ] do
                                match PathPickerIO.read request CancellationToken.None with
                                | Ok(PathPickerReadResult.Directory(listing, _)) ->
                                    Expect.equal listing.directory home "all home spellings normalize to the same path"

                                    Expect.equal
                                        (Path.GetDirectoryName listing.directory)
                                        root.FullName
                                        "Parent leaves the home directory"
                                | result -> failtestf "Could not read home %O" result
                        finally
                            Environment.SetEnvironmentVariable("HOME", saved)
                            root.Delete true
                )

                testCaseTask "independent sheets retain focus between Filter and settings rows"
                <| fun () ->
                    task {
                        use peer = new Galatea.App.ClientConnectionFixture()
                        use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        let presentation = TestPresentation(width = 80, height = 24)

                        let shown value =
                            presentation.WaitFor(value, lifetime.Token)

                        let key = PanelList.SettingsFields.terminalKey

                        let running =
                            TestTerminalClient.runIn presentation directory "main" peer.Connection lifetime.Token

                        do!
                            Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! shown "❯ "
                                        presentation.Push "/Status\r"
                                        do! shown "◇ Status"

                                        let! scope = presentation.WaitForPanelScope(lifetime.Token)
                                        do! presentation.WaitForFocusedMetric(scope.key "scroll", lifetime.Token)

                                        presentation.Push "\u001b[C"
                                        do! shown "◇ Status"
                                        presentation.Push "\u001b"
                                        do! presentation.WaitForAbsent("◇ Status", lifetime.Token)
                                        presentation.Push "/context\r"
                                        do! shown "◇ Context"

                                        let! contextScope = presentation.WaitForPanelScope(lifetime.Token)

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                contextScope.key "scroll",
                                                lifetime.Token
                                            )

                                        presentation.Push "\u001b"
                                        do! presentation.WaitForAbsent("◇ Context", lifetime.Token)
                                        presentation.Push "/config\r"

                                        let mutable loaded = false

                                        while not loaded do
                                            let! request = peer.ReadRequest lifetime.Token

                                            match request with
                                            | Request.Settings(id, SettingsRequest.Get directory) ->
                                                do!
                                                    peer.Notify(
                                                        ServerFrame.Reply(
                                                            id,
                                                            HostReply.Settings(SettingsFixtures.defaults)
                                                        ),
                                                        lifetime.Token
                                                    )

                                                loaded <- directory.IsNone
                                            | _ -> ()

                                        do! shown "openai / echo"
                                        do! shown "◇ Config"
                                        let filter = PanelKeys.entry PanelKind.Settings FormField.SettingsFilter
                                        do! presentation.WaitForFocusedMetric(key, lifetime.Token)
                                        presentation.Push "/"
                                        do! presentation.WaitForFocusedMetric(filter, lifetime.Token)
                                        presentation.Push "\u001b[B"
                                        do! presentation.WaitForFocusedMetric(key, lifetime.Token)
                                        let settingsList = key
                                        presentation.Push "/workdir\u001b[B"
                                        do! presentation.WaitForFocusedMetric(settingsList, lifetime.Token)
                                        do! shown "Working directory"
                                        presentation.Push "\r"
                                        do! shown "Choose Working directory"
                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedMetric(settingsList, lifetime.Token)

                                        Expect.stringStarts
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "Working directory"
                                            "cancel returns to the same row"

                                        presentation.Push "\u001b"
                                        do! presentation.WaitForAbsent("[Esc Clear filter]", lifetime.Token)
                                        presentation.Push "/Providers\u001b[B\r"

                                        let providers = PanelList.ConfigCollection.terminalKey

                                        do! presentation.WaitForFocusedMetric(providers, lifetime.Token)
                                        do! shown "+ Add provider"

                                        let! bounds =
                                            presentation.WaitForFrame(
                                                "provider collection heading",
                                                (fun frame ->
                                                    frame.ClippedBounds providers
                                                    |> Option.filter (fun _ -> frame.ScreenContains "+ Add provider")),
                                                lifetime.Token
                                            )

                                        presentation.ClickAt(bounds.X, bounds.Y)

                                        // Focus-out follows the mouse release through the input queue.
                                        presentation.Push "\u001b[O"
                                        let ui = presentation.App.Value

                                        let! dispatched =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () -> not ui.WindowFocused),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue dispatched "the UI dispatched input through focus-out"
                                        let! afterClick = presentation.PostAndWaitForFrame(ignore, lifetime.Token)
                                        presentation.Push "\u001b[I"

                                        Expect.stringStarts
                                            (afterClick.FocusedListItem |> Option.defaultValue "")
                                            "openai"
                                            "clicking a heading keeps the configured provider selected"

                                        presentation.Push "\u001b[B"

                                        let! moved =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () ->
                                                    presentation.FocusedListItem
                                                    |> Option.exists (fun row ->
                                                        row.StartsWith("Anthropic", StringComparison.Ordinal))),
                                                TimeSpan.FromSeconds 3.
                                            )

                                        Expect.isTrue moved "Down skips the separator and preset heading"

                                        presentation.Push "\r"

                                        do!
                                            presentation.WaitForFocusedMetric(
                                                "settings-detail:entry:detail:provider:name",
                                                lifetime.Token
                                            )

                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedMetric(providers, lifetime.Token)

                                        Expect.stringStarts
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "Anthropic"
                                            "Escape returns from the direct provider form"

                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedMetric(settingsList, lifetime.Token)

                                        Expect.stringStarts
                                            (presentation.FocusedListItem |> Option.defaultValue "")
                                            "Providers"
                                            "Escape returns from the collection to its Config row"

                                        presentation.Push "\u001b"
                                        do! presentation.WaitForAbsent("[Esc Clear filter]", lifetime.Token)
                                        presentation.Push "\u001b"
                                        do! presentation.WaitForFocusedRegion("composer", lifetime.Token)
                                        presentation.Push "\u0010Avatar\r"

                                        do! presentation.WaitForFocusedMetric(settingsList, lifetime.Token)
                                        do! shown "Avatar model"
                                        presentation.Push "\r"
                                        do! shown "Choose Model"
                                    })
                                (fun () ->
                                    task {
                                        lifetime.Cancel()
                                        do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                    })
                    }
            ]
    ]


let private staleWorker =
    testCaseTask "stale work leaves the path picker worker idle"
    <| fun () ->
        task {
            use stop = new CancellationTokenSource()

            let worker =
                PathPickerWorker(
                    (fun _ _ -> failtest "A stale read reached the filesystem."),
                    (fun _ -> failtest "A stale read published a result."),
                    stop.Token
                )

            worker.Reconcile(None, Some "current")
            worker.Search("stale", directory, "query", 0)
            let completion = worker.Completion
            let stayedIdle = completion.IsCompletedSuccessfully
            stop.Cancel()
            do! completion.WaitAsync(TimeSpan.FromSeconds 3.)
            Expect.isTrue stayedIdle "rejecting stale work does not start the worker"
        }


open Galatea.TestSupport
open Galatea.App.ClientTestFixture.Panel

let private panelInteractionTests =
    testList
        "path picker gestures/unit"
        [
            for normal, typed in
                [
                    for normal in [ false; true ] do
                        for typed in [ ""; "src"; "/other" ] -> normal, typed
                ] do
                testCase (
                    sprintf "PathPicker filter Escape preserves delayed directory read normal=%b query=%O" normal typed
                )
                <| fun () ->
                    let loading, effects =
                        if normal then
                            picker () |> browse PathPickerAction.Home
                        else
                            initial ()
                            |> act (ClientAction.BrowseSetting(FormField.Session SettingField.Workdir))

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.ReadPathPicker(id, _) -> Some id
                            | _ -> None)

                    let cleared =
                        loading
                        |> routeFocused "/"
                        |> fst
                        |> typeFocused typed
                        |> fst
                        |> routeFocused "Esc"
                        |> fst

                    let picker =
                        match cleared.panel.Value.state with
                        | PanelPage.PathPicker picker -> picker
                        | _ -> failtest "picker expected"

                    Expect.isSome picker.reading "filter clear keeps initial I/O"

                    let listing =
                        {
                            directory = "/project"
                            entries =
                                [
                                    {
                                        path = "/project/src"
                                        name = "src"
                                        kind = PathEntryKind.Directory
                                        hidden = false
                                    }
                                ]
                            truncated = false
                        }

                    let loaded, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Directory(listing, None))))
                            cleared

                    let picker =
                        match loaded.panel.Value.state with
                        | PanelPage.PathPicker picker -> picker
                        | _ -> failtest "picker expected"

                    Expect.equal picker.root (Some listing) "delayed listing populates root and entries"
                    Expect.isNone picker.reading "read completes"
                    let screen, tree = frame 110 40 ignore loaded
                    Expect.stringContains screen "src/" "directory entries render"

                    match (find (PanelKeys.button PanelKind.PathPicker "path-select-folder") tree).Element.Node with
                    | Button _ -> ()
                    | _ -> failtest "folder selection must be enabled after loading"
            testCase "PathPicker Alt arrows travel locally while its filter keeps bare Left"
            <| fun () ->
                let picker =
                    picker ()
                    |> PanelRouter.update (fun panel ->
                        match panel.state with
                        | PanelPage.PathPicker state ->
                            let history =
                                { state with
                                    back = [ { directory = "/"; highlighted = None } ]
                                    forward =
                                        [
                                            {
                                                directory = "/project/src"
                                                highlighted = None
                                            }
                                        ]
                                }

                            { panel with
                                state = PanelPage.PathPicker history
                            }
                        | _ -> panel)

                for chord, expected in [ "Alt+Left", "/"; "Alt+Right", "/project/src" ] do
                    let next, effects = routeFocused chord picker
                    Expect.equal next.panel.Value.name PanelKind.PathPicker "the picker remains open"

                    match effects with
                    | [ ClientEffect.ReadPathPicker(_, PathPickerRead.List directory) ] ->
                        Expect.equal directory expected "the picker travels to its history entry"
                    | other -> failtestf "Expected a single path read, got %O" other

                let filtering = picker |> routeFocused "/" |> fst |> typeFocused "abc" |> fst
                let moved, effects = routeFocused "Left" filtering
                Expect.equal moved.panel.Value.name PanelKind.PathPicker "bare Left stays in the filter"

                Expect.equal
                    (ClientEditors.pageEditor moved.panel.Value FormField.PathFilter "").Cursor
                    2
                    "bare Left moves the filter cursor"

                Expect.isEmpty effects "caret motion sends no request"
            testCase "PathPicker Escape cancels an explicit path submission before its late selection"
            <| fun () ->
                let filtering = picker () |> routeFocused "/" |> fst |> typeFocused "/chosen" |> fst
                let submitted, effects = routeFocused "Enter" filtering

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.ReadPathPicker(id, _) -> Some id
                        | _ -> None)

                let cleared = routeFocused "Esc" submitted |> fst

                let picker =
                    match cleared.panel.Value.state with
                    | PanelPage.PathPicker picker -> picker
                    | _ -> failtest "picker expected"

                Expect.isNone picker.reading "Escape cancels the explicit path submission"

                let replied, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected "/chosen")))
                        cleared

                Expect.equal replied.panel cleared.panel "late path selection is ignored"
                Expect.isEmpty effects "cancelled path cannot apply a working directory"
            testCase "path filter submit returns to tree and absolute path resolves asynchronously"
            <| fun () ->
                let state = picker () |> apply (ClientAction.FocusPanelFilter FormField.PathFilter)

                let filtered, effects =
                    invoke
                        "Enter"
                        (PanelKeys.entry PanelKind.PathPicker FormField.PathFilter)
                        (state |> setField FormField.PathFilter "src")

                Expect.isEmpty effects "filter does not read disk"

                Expect.equal
                    filtered.focusOrigin.key
                    (Some(filtered.panel.Value.ControlKey(main PanelKind.PathPicker)))
                    "returns to tree"

                let _, effects =
                    invoke
                        "Enter"
                        (PanelKeys.entry PanelKind.PathPicker FormField.PathFilter)
                        (state |> setField FormField.PathFilter "~/src")

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.ReadPathPicker(_, PathPickerRead.Resolve("~/src", PathPickerKind.Folder)) ->
                             true
                         | _ -> false))
                    "path jump retained"
        ]


let tests =
    testList "Settings path picker" (existingTests @ [ panelInteractionTests; testList "unit" [ staleWorker ] ])
