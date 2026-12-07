namespace Galatea.Tui

open System
open System.IO
open Galatea.Terminal

[<RequireQualifiedAccess>]
type PathPickerKind =
    | Folder
    | File of extensions: string list

type PathPickerOptions =
    {
        label: string
        kind: PathPickerKind
        clearable: bool
    }

[<RequireQualifiedAccess>]
type PathPickerOutcome =
    | Selected of string
    | Cleared
    | Cancelled

[<RequireQualifiedAccess>]
type PathEntryKind =
    | Directory
    | LinkedDirectory
    | File

type PathEntry =
    {
        path: string
        name: string
        kind: PathEntryKind
        hidden: bool
    }

type PathListing =
    {
        directory: string
        entries: PathEntry list
        truncated: bool
    }

[<RequireQualifiedAccess>]
type PathPickerRead =
    | Start of target: PathPickerKind * current: string * workdir: string
    | List of directory: string
    | Home
    | ChooseFolder of directory: string
    | Resolve of input: string * target: PathPickerKind

[<RequireQualifiedAccess>]
type PathPickerReadResult =
    | Directory of PathListing * highlighted: string option
    | Selected of string

[<RequireQualifiedAccess>]
type PathTravel =
    | Open of highlighted: string option
    | Submit
    | Back
    | Forward
    | Expand of directory: string

type PathPickerLocation =
    {
        directory: string
        highlighted: string option
    }

[<RequireQualifiedAccess>]
type PathPickerDestination =
    | FooterWorkdir
    | PanelField of panel: PanelId * field: FormField

[<NoComparison>]
type PathPickerState =
    {
        destination: PathPickerDestination
        start: PathPickerRead
        options: PathPickerOptions
        filter: TextEditor
        selectedPath: string option
        notice: string option
        root: PathListing option
        back: PathPickerLocation list
        forward: PathPickerLocation list
        expanded: Map<string, PathListing>
        reading: (string * PathTravel * string) option
        showHidden: bool
        showAllFiles: bool
    }

[<RequireQualifiedAccess>]
[<NoComparison>]
type PathPickerAction =
    | Activate of path: string
    | Expand of path: string
    | Collapse of path: string
    | Back
    | Forward
    | Parent
    | Home
    | SubmitInput
    | ToggleHidden
    | ToggleAllFiles
    | SelectFolder
    | Clear
    | Cancel
    | FocusFilter
    | FocusList
    | EditFilter of TextEditor
    | Select of string

type PathTreeRow =
    {
        entry: PathEntry
        ancestorsContinue: bool list
        last: bool
        expanded: bool
    }

[<RequireQualifiedAccess>]
type PathTreeItem =
    | Parent
    | Entry of PathTreeRow

[<RequireQualifiedAccess>]
type PathPickerCommand =
    | Stay
    | Focus of key: string
    | Read of PathTravel * PathPickerRead
    | Complete of PathPickerOutcome

module internal PathPicker =
    let maximumEntries = 512

    let listKey = PanelList.Paths

    let matchesFile kind path =
        match kind with
        | PathPickerKind.Folder -> false
        | PathPickerKind.File extensions ->
            let extension = Path.GetExtension(path: string)

            List.isEmpty extensions
            || List.exists
                (fun (valid: string) -> valid.Equals(extension, StringComparison.OrdinalIgnoreCase))
                extensions

    let init destination (options: PathPickerOptions) current workdir =
        {
            destination = destination
            start = PathPickerRead.Start(options.kind, current, workdir)
            options = options
            filter = EmptyEditor.value
            selectedPath = None
            notice = None
            root = None
            back = []
            forward = []
            expanded = Map.empty
            reading = None
            showHidden = false
            showAllFiles = false
        }

    let filterKey = PanelKeys.entry PanelKind.PathPicker FormField.PathFilter

    let isPath (input: string) =
        Path.IsPathFullyQualified input
        || input = "~"
        || input.StartsWith("~/", StringComparison.Ordinal)

    let filter (input: string) =
        let query = input.Trim()
        if isPath query then "" else query

    let parentDirectory (picker: PathPickerState) =
        picker.root
        |> Option.bind (fun listing -> Path.GetDirectoryName listing.directory |> Option.ofObj)

    let treeKey =
        function
        | PathTreeItem.Parent -> ".."
        | PathTreeItem.Entry row -> row.entry.path

    let rows input (picker: PathPickerState) =
        let query = filter input
        let showHidden = picker.showHidden || query.StartsWith('.')

        let visible entry =
            (showHidden || not entry.hidden)
            && (entry.kind <> PathEntryKind.File
                || picker.options.kind = PathPickerKind.Folder
                || picker.showAllFiles
                || matchesFile picker.options.kind entry.path)

        let rec branches (listing: PathListing) =
            let filtered =
                [
                    for entry in listing.entries do
                        if visible entry then
                            let children = picker.expanded.TryFind entry.path
                            let descendants = children |> Option.map branches |> Option.defaultValue []

                            if
                                query = ""
                                || entry.name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                || not descendants.IsEmpty
                            then
                                yield entry, descendants, children.IsSome
                ]

            [
                for index, (entry, descendants, expanded) in List.indexed filtered do
                    let last = index = filtered.Length - 1

                    yield
                        {
                            entry = entry
                            ancestorsContinue = []
                            last = last
                            expanded = expanded
                        }

                    for row in descendants do
                        yield
                            { row with
                                ancestorsContinue = not last :: row.ancestorsContinue
                            }
            ]

        picker.root |> Option.map branches |> Option.defaultValue []

    let tree input picker =
        [
            if filter input = "" && (parentDirectory picker).IsSome then
                yield PathTreeItem.Parent

            yield! rows input picker |> List.map PathTreeItem.Entry
        ]

    let beginRead id intent picker =
        { picker with
            reading = Some(id, intent, picker.filter.Text)
            notice = None
        }

    let suspend picker = { picker with reading = None }

    let clearFilter picker =
        let picker =
            { picker with
                filter = picker.filter.Replace ""
            }

        match picker.reading with
        | Some(_, PathTravel.Submit, _) -> suspend picker
        | _ -> picker

    let update action (picker: PathPickerState) =
        let stay picker = picker, PathPickerCommand.Stay

        let read intent request =
            picker, PathPickerCommand.Read(intent, request)

        let complete outcome =
            picker, PathPickerCommand.Complete outcome

        let directory intent path = read intent (PathPickerRead.List path)

        let entry path =
            rows picker.filter.Text picker
            |> List.tryFind (fun row -> row.entry.path = path)

        match action with
        | PathPickerAction.FocusFilter -> picker, PathPickerCommand.Focus filterKey
        | PathPickerAction.FocusList -> picker, PathPickerCommand.Focus listKey.terminalKey
        | PathPickerAction.EditFilter editor -> stay { picker with filter = editor }
        | PathPickerAction.Select path -> stay { picker with selectedPath = Some path }
        | PathPickerAction.ToggleHidden ->
            stay
                { picker with
                    showHidden = not picker.showHidden
                }
        | PathPickerAction.ToggleAllFiles when picker.options.kind <> PathPickerKind.Folder ->
            stay
                { picker with
                    showAllFiles = not picker.showAllFiles
                }
        | PathPickerAction.Clear when picker.options.clearable -> complete PathPickerOutcome.Cleared
        | PathPickerAction.Cancel -> complete PathPickerOutcome.Cancelled
        | PathPickerAction.Home -> read (PathTravel.Open None) PathPickerRead.Home
        | PathPickerAction.SubmitInput ->
            let input = picker.filter.Text.Trim()

            if isPath input then
                read PathTravel.Submit (PathPickerRead.Resolve(input, picker.options.kind))
            elif picker.reading.IsNone && picker.root.IsSome then
                picker, PathPickerCommand.Focus listKey.terminalKey
            else
                stay picker
        | PathPickerAction.Back ->
            match picker.back with
            | location :: _ -> directory PathTravel.Back location.directory
            | [] -> stay picker
        | PathPickerAction.Forward ->
            match picker.forward with
            | location :: _ -> directory PathTravel.Forward location.directory
            | [] -> stay picker
        | PathPickerAction.Parent ->
            match picker.root, parentDirectory picker with
            | Some root, Some parent -> directory (PathTravel.Open(Some root.directory)) parent
            | _ -> stay picker
        | _ when picker.reading.IsSome -> stay picker
        | PathPickerAction.SelectFolder when picker.options.kind = PathPickerKind.Folder ->
            match picker.root with
            | Some root -> read (PathTravel.Open None) (PathPickerRead.ChooseFolder root.directory)
            | None -> stay picker
        | PathPickerAction.Activate path ->
            match entry path with
            | Some {
                       entry = { kind = PathEntryKind.File }
                   } when matchesFile picker.options.kind path ->
                read (PathTravel.Open None) (PathPickerRead.Resolve(path, picker.options.kind))
            | Some {
                       entry = { kind = PathEntryKind.File }
                   } ->
                let message =
                    match picker.options.kind with
                    | PathPickerKind.File extensions ->
                        "Choose a file ending in " + String.concat " or " extensions + "."
                    | PathPickerKind.Folder -> "Files are previews. Use Select this folder to confirm the open folder."

                stay { picker with notice = Some message }
            | Some _ -> directory (PathTravel.Open None) path
            | None -> stay picker
        | PathPickerAction.Expand path ->
            match entry path with
            | Some {
                       entry = { kind = PathEntryKind.Directory }
                       expanded = false
                   } ->
                if picker.expanded.Count >= 12 then
                    stay
                        { picker with
                            notice = Some "Collapse a branch before expanding another folder."
                        }
                else
                    directory (PathTravel.Expand path) path
            | _ -> stay picker
        | PathPickerAction.Collapse path ->
            let rec remove directory (expanded: Map<string, PathListing>) =
                match expanded.TryFind directory with
                | None -> expanded
                | Some listing ->
                    (expanded.Remove directory, listing.entries)
                    ||> List.fold (fun remaining entry -> remove entry.path remaining)

            if picker.expanded.ContainsKey path then
                stay
                    { picker with
                        expanded = remove path picker.expanded
                        selectedPath = Some path
                        notice = None
                    }
            else
                stay picker
        | _ -> stay picker

    let private acceptDirectory intent input listing highlighted (picker: PathPickerState) =
        match intent with
        | PathTravel.Expand directory ->
            { picker with
                expanded = picker.expanded.Add(directory, listing)
                notice = None
            }
        | _ ->
            let prior =
                picker.root
                |> Option.map (fun root ->
                    {
                        directory = root.directory
                        highlighted = picker.selectedPath
                    })

            let push history =
                (Option.toList prior @ history) |> List.truncate 64

            let back, forward, focus =
                match intent, picker.back, picker.forward with
                | PathTravel.Back, previous :: rest, _ -> rest, push picker.forward, previous.highlighted
                | PathTravel.Forward, _, next :: rest -> push picker.back, rest, next.highlighted
                | (PathTravel.Open _ | PathTravel.Submit), _, _ ->
                    let highlight =
                        match intent with
                        | PathTravel.Open focus -> Option.orElse highlighted focus
                        | _ -> highlighted

                    if prior |> Option.exists (fun location -> location.directory <> listing.directory) then
                        push picker.back, [], highlight
                    else
                        picker.back, picker.forward, highlight
                | _ -> picker.back, picker.forward, None

            let showHidden =
                picker.showHidden
                || (listing.entries
                    |> List.exists (fun entry -> Some entry.path = focus && entry.hidden))

            let ready =
                { picker with
                    root = Some listing
                    back = back
                    forward = forward
                    expanded = Map.empty
                    showHidden = showHidden
                }

            let filter =
                if ready.filter.Text = input then
                    ready.filter.Replace ""
                else
                    ready.filter

            let tree = tree filter.Text ready

            let selected =
                tree
                |> List.tryFind (fun row -> Some(treeKey row) = focus)
                |> Option.orElseWith (fun () -> tree |> List.tryFind ((<>) PathTreeItem.Parent))
                |> Option.orElseWith (fun () -> List.tryHead tree)

            { ready with
                filter = filter
                selectedPath = selected |> Option.map treeKey
                notice = None
            }

    let received id result (picker: PathPickerState) =
        match picker.reading with
        | Some(expected, intent, input) when id = expected ->
            let ready = suspend picker

            match result with
            | Ok(PathPickerReadResult.Selected path) ->
                ready, PathPickerCommand.Complete(PathPickerOutcome.Selected path)
            | Ok(PathPickerReadResult.Directory(listing, highlighted)) ->
                acceptDirectory intent input listing highlighted ready, PathPickerCommand.Stay
            | Error problem -> { ready with notice = Some problem }, PathPickerCommand.Stay
        | _ -> picker, PathPickerCommand.Stay
