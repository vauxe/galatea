namespace Galatea.Tui

open System
open System.IO

[<RequireQualifiedAccess>]
type PathPickerKind =
    | Folder
    | File of extensions: string list

type PathPickerTarget =
    { field: PanelField
      label: string
      kind: PathPickerKind
      clearable: bool }

module internal PathPickerTarget =
    let tryCreate field =
        let folder = PathPickerKind.Folder
        let file extensions = PathPickerKind.File extensions

        let target label kind clearable =
            Some
                { field = field
                  label = label
                  kind = kind
                  clearable = clearable }

        match field with
        | PanelField.ProfileDirectory _ -> target "Session directory" folder false
        | PanelField.Detail(DetailFieldId.ChannelMember ChannelMemberField.Workdir) ->
            target "Working directory" folder false
        | PanelField.Detail(DetailFieldId.Provider ProviderField.AuthFile) -> target "Auth file" (file [ ".json" ]) true
        | PanelField.Detail(DetailFieldId.Mount MountField.TokenFile) -> target "Token file" (file []) true
        | PanelField.Session SettingField.Workdir -> target SettingField.Workdir.label folder false
        | PanelField.Default SettingField.AuthFile -> target SettingField.AuthFile.label (file [ ".json" ]) true
        | PanelField.Avatar AvatarSettingField.Model -> target AvatarSettingField.Model.label (file [ ".pmx" ]) true
        | _ -> None

    let matchesFile kind path =
        match kind with
        | PathPickerKind.Folder -> false
        | PathPickerKind.File extensions ->
            let extension = Path.GetExtension(path: string)

            List.isEmpty extensions
            || List.exists
                (fun (valid: string) -> valid.Equals(extension, StringComparison.OrdinalIgnoreCase))
                extensions

[<RequireQualifiedAccess>]
type PathEntryKind =
    | Directory
    | LinkedDirectory
    | File

type PathEntry =
    { path: string
      name: string
      kind: PathEntryKind
      hidden: bool }

type PathListing =
    { directory: string
      entries: PathEntry list
      truncated: bool }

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
    { directory: string
      highlighted: string option }

type PathPickerState =
    { target: PathPickerTarget
      settingsVersion: string
      root: PathListing option
      back: PathPickerLocation list
      forward: PathPickerLocation list
      expanded: Map<string, PathListing>
      reading: (string * PathTravel * string) option
      showHidden: bool
      showAllFiles: bool }

[<RequireQualifiedAccess>]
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

type PathTreeRow =
    { entry: PathEntry
      ancestorsContinue: bool list
      last: bool
      expanded: bool }

[<RequireQualifiedAccess>]
type PathTreeItem =
    | Parent
    | Entry of PathTreeRow

module internal PathPicker =
    let maximumEntries = 512

    let listKey =
        { panel = PanelKind.PathPicker
          slot = PanelListSlot.Main }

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
                || picker.target.kind = PathPickerKind.Folder
                || picker.showAllFiles
                || PathPickerTarget.matchesFile picker.target.kind entry.path)

        let rec branches (listing: PathListing) =
            let filtered =
                [ for entry in listing.entries do
                      if visible entry then
                          let children = picker.expanded.TryFind entry.path
                          let descendants = children |> Option.map branches |> Option.defaultValue []

                          if
                              query = ""
                              || entry.name.Contains(query, StringComparison.OrdinalIgnoreCase)
                              || not descendants.IsEmpty
                          then
                              yield entry, descendants, children.IsSome ]

            [ for index, (entry, descendants, expanded) in List.indexed filtered do
                  let last = index = filtered.Length - 1

                  yield
                      { entry = entry
                        ancestorsContinue = []
                        last = last
                        expanded = expanded }

                  for row in descendants do
                      yield
                          { row with
                              ancestorsContinue = not last :: row.ancestorsContinue } ]

        picker.root |> Option.map branches |> Option.defaultValue []

    let tree input picker =
        [ if filter input = "" && (parentDirectory picker).IsSome then
              yield PathTreeItem.Parent

          yield! rows input picker |> List.map PathTreeItem.Entry ]
