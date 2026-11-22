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
        | PanelField.Session SettingField.Workdir -> target SettingField.Workdir.label folder false
        | PanelField.Default SettingField.LocalRoot -> target SettingField.LocalRoot.label folder true
        | PanelField.Default SettingField.AuthFile -> target SettingField.AuthFile.label (file [ ".json" ]) true
        | PanelField.Avatar avatar ->
            match avatar with
            | AvatarSettingField.Model -> target avatar.label (file [ ".pmx" ]) true
            | AvatarSettingField.Motion -> target avatar.label (file [ ".vmd"; ".json" ]) true
            | AvatarSettingField.Layout
            | AvatarSettingField.Display -> None
        | _ -> None

    let matchesFile kind path =
        match kind with
        | PathPickerKind.Folder -> false
        | PathPickerKind.File extensions ->
            let extension = Path.GetExtension(path: string)

            extensions
            |> List.exists (fun valid -> valid.Equals(extension, StringComparison.OrdinalIgnoreCase))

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
    | Start of target: PathPickerKind * current: string * model: string option * workdir: string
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
    | Authored

type PathTreeRow =
    { entry: PathEntry
      ancestorsContinue: bool list
      last: bool
      expanded: bool }

module internal PathPicker =
    let maximumEntries = 512

    let listKey =
        { panel = PanelKind.PathPicker
          slot = PanelListSlot.Main }

    let motion field =
        field = PanelField.Avatar AvatarSettingField.Motion

    let isPath (input: string) =
        Path.IsPathFullyQualified input
        || input = "~"
        || input.StartsWith("~/", StringComparison.Ordinal)
        || input = "~\\"
        || (OperatingSystem.IsWindows() && input.StartsWith("~\\", StringComparison.Ordinal))

    let filter (input: string) =
        let query = input.Trim()
        if isPath query then "" else query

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
