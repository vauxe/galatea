namespace Galatea.Tui

open System
open System.IO
open System.Text.Json
open Galatea.Terminal
open Galatea
open Galatea.ResultWorkflow

[<RequireQualifiedAccess>]
type ClientTheme =
    | Auto
    | Dark
    | Light
    | Custom of id: string

    member this.key =
        match this with
        | ClientTheme.Auto -> "auto"
        | ClientTheme.Dark -> "dark"
        | ClientTheme.Light -> "light"
        | ClientTheme.Custom id -> id

    member this.label =
        match this with
        | ClientTheme.Auto -> "Auto"
        | ClientTheme.Dark -> "Dark"
        | ClientTheme.Light -> "Light"
        | ClientTheme.Custom id -> id

module ClientTheme =
    let ordered = [ ClientTheme.Auto; ClientTheme.Dark; ClientTheme.Light ]

    let validCustomId (id: string) =
        let alnum c =
            Char.IsAsciiLetterLower c || Char.IsAsciiDigit c

        not (String.IsNullOrEmpty id)
        && id.Length <= 64
        && alnum id[0]
        && Seq.forall (fun c -> alnum c || c = '-' || c = '_' || c = '.') id
        && not (id.Contains("..", StringComparison.Ordinal))
        && not (ordered |> List.exists (fun theme -> theme.key = id))

    let parse raw =
        match raw with
        | "auto" -> Ok ClientTheme.Auto
        | "dark" -> Ok ClientTheme.Dark
        | "light" -> Ok ClientTheme.Light
        | id when validCustomId id -> Ok(ClientTheme.Custom id)
        | _ -> Error "$.theme must be auto, dark, light, or a valid theme name."

module VsCodeTheme =
    type Swatch = { color: Color; alpha: float }

    let internal tryHex (value: string) =
        let error = "Invalid hexadecimal theme color."

        let digit position =
            match value[position] with
            | c when c >= '0' && c <= '9' -> Ok(int c - int '0')
            | c when c >= 'a' && c <= 'f' -> Ok(int c - int 'a' + 10)
            | c when c >= 'A' && c <= 'F' -> Ok(int c - int 'A' + 10)
            | _ -> Error error

        let channel index =
            result {
                if value.Length <= 5 then
                    let! nibble = digit (1 + index)
                    return byte (17 * nibble)
                else
                    let! high = digit (1 + index * 2)
                    let! low = digit (2 + index * 2)
                    return byte (16 * high + low)
            }

        result {
            do! check (not (String.IsNullOrEmpty value) && value[0] = '#') error
            do! check (value.Length = 4 || value.Length = 5 || value.Length = 7 || value.Length = 9) error
            let! red = channel 0
            let! green = channel 1
            let! blue = channel 2

            let! alpha =
                if value.Length = 5 || value.Length = 9 then
                    channel 3
                else
                    Ok 255uy

            return
                {
                    color = Rgb(red, green, blue)
                    alpha = float alpha / 255.
                }
        }

    let hex value =
        tryHex value
        |> Result.defaultWith (fun reason -> raise (FormatException reason))

    let composite background swatch =
        ColorPalette.blend background swatch.color swatch.alpha

    type ThemeData =
        {
            isLight: bool
            name: string option
            colors: Map<string, Swatch>
            scopes: Map<string, Swatch>
            globalForeground: Swatch option
            globalBackground: Swatch option
            semanticTokens: Map<string, Swatch>
        }

    type CustomTheme =
        {
            id: string
            name: string
            isLight: bool
            fileName: string
            data: ThemeData
        }

    let private empty =
        {
            isLight = false
            name = None
            colors = Map.empty
            scopes = Map.empty
            globalForeground = None
            globalBackground = None
            semanticTokens = Map.empty
        }

    let private property (name: string) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Object then
            let mutable found = None
            let mutable repeated = false

            for item in element.EnumerateObject() do
                if item.NameEquals name then
                    repeated <- found.IsSome
                    found <- Some item.Value

            if repeated then
                Error $"Duplicate theme property '{name}'."
            else
                Ok found
        else
            Ok None

    let private stringValue (element: JsonElement) =
        if element.ValueKind = JsonValueKind.String then
            StrictJson.text element
            |> ofOption "Invalid Unicode in theme JSON."
            |> Result.map (Some >> Option.filter (String.IsNullOrWhiteSpace >> not))
        else
            Ok None

    let private singleLine (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c || c = '\u2028' || c = '\u2029'))
        |> Seq.toArray
        |> String
        |> _.Trim()

    let private textProperty name element =
        property name element
        |> Result.bind (traverseOption stringValue)
        |> Result.map Option.flatten

    let private overlay key read root initial =
        result {
            let! fields = property key root

            match fields with
            | None -> return initial
            | Some fields ->
                do! check (fields.ValueKind = JsonValueKind.Object) (key + " must be an object.")
                let mutable colors = initial

                for field in fields.EnumerateObject() do
                    do! check (StrictJson.validPropertyName field) "Invalid Unicode in theme key."
                    let! value = read field.Value

                    match value with
                    | None -> ()
                    | Some value ->
                        let! swatch = tryHex value
                        colors <- Map.add field.Name swatch colors

                return colors
        }

    // Keep declared polarity separate until the final child has overridden the canvas.
    let private readLayer (parent, kind, hasTokens) (root: JsonElement) =
        result {
            do! check (root.ValueKind = JsonValueKind.Object) "Expected a theme object."
            let! colors = overlay "colors" stringValue root parent.colors

            let! semantic =
                overlay
                    "semanticTokenColors"
                    (fun field ->
                        result {
                            match! stringValue field with
                            | Some _ as value -> return value
                            | None -> return! textProperty "foreground" field
                        })
                    root
                    parent.semanticTokens

            let! tokens = property "tokenColors" root
            let mutable scopes = parent.scopes
            let mutable globalFg = parent.globalForeground
            let mutable globalBg = parent.globalBackground

            for rules in Option.toList tokens do
                do! check (rules.ValueKind = JsonValueKind.Array) "tokenColors must be an array."

                for rule in rules.EnumerateArray() do
                    let! settings = property "settings" rule

                    for settings in Option.toList settings do
                        let! foreground = textProperty "foreground" settings
                        let! fg = traverseOption tryHex foreground

                        match! property "scope" rule with
                        | None ->
                            let! background = textProperty "background" settings
                            let! bg = traverseOption tryHex background
                            globalFg <- Option.orElse globalFg fg
                            globalBg <- Option.orElse globalBg bg
                        | Some scope ->
                            for swatch in Option.toList fg do
                                let selectors =
                                    if scope.ValueKind = JsonValueKind.Array then
                                        scope.EnumerateArray() :> seq<_>
                                    else
                                        Seq.singleton scope

                                for selector in selectors do
                                    let! text = stringValue selector

                                    for text in Option.toList text do
                                        for key in
                                            text.Split(
                                                ',',
                                                StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries
                                            ) do
                                            scopes <- scopes.Add(key, swatch)

            let! kind =
                result {
                    match! property "type" root with
                    | None -> return kind
                    | Some value ->
                        match! stringValue value with
                        | Some("dark" | "hcDark" | "hc-black") -> return Some false
                        | Some("light" | "hcLight" | "hc-light") -> return Some true
                        | _ -> return! Error "Invalid theme type."
                }

            let! name = textProperty "name" root
            let name = name |> Option.map singleLine |> Option.filter ((<>) "")

            return
                { parent with
                    name = Option.orElse parent.name name
                    colors = colors
                    scopes = scopes
                    semanticTokens = semantic
                    globalForeground = globalFg
                    globalBackground = globalBg
                },
                kind,
                hasTokens || tokens.IsSome
        }

    let private finish (data, kind, hasTokens) =
        if
            not (
                hasTokens
                || not data.semanticTokens.IsEmpty
                || data.colors.ContainsKey "editor.background"
                || data.colors.ContainsKey "editor.foreground"
            )
        then
            Error "Missing editor.background, editor.foreground, tokenColors or semanticTokenColors."
        else
            let light =
                kind
                |> Option.defaultWith (fun () ->
                    data.colors.TryFind "editor.background"
                    |> Option.orElse data.globalBackground
                    |> Option.exists (fun bg ->
                        ColorPalette.contrast (Rgb(0uy, 0uy, 0uy)) bg.color >
                            ColorPalette.contrast (Rgb(255uy, 255uy, 255uy)) bg.color))

            Ok { data with isLight = light }

    let private jsonOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    let private attempt work =
        try
            work ()
        with
        | :? JsonException as ex -> Error $"Invalid JSON at line {ex.LineNumber}."
        | :? ArgumentException
        | :? InvalidDataException
        | :? IOException
        | :? UnauthorizedAccessException
        | :? NotSupportedException as ex -> Error(singleLine ex.Message)

    let parse (json: string) =
        attempt (fun () ->
            use doc = JsonDocument.Parse(json, jsonOptions)
            readLayer (empty, None, false) doc.RootElement |> Result.bind finish)

    let rec tryToken data (scope: string) =
        match data.scopes.TryFind scope with
        | Some value -> Some value
        | None ->
            let dot = scope.LastIndexOf '.'

            if dot < 0 then
                None
            else
                tryToken data (scope.Substring(0, dot))

    let directory (preferencesPath: string option) =
        preferencesPath
        |> Option.map (fun path -> Path.Combine(Path.GetDirectoryName path |> nonNull, "themes"))

    let private isLink (info: FileSystemInfo) =
        not (isNull info.LinkTarget)
        || (info.Exists
            && info.Attributes &&& FileAttributes.ReparsePoint <> enum<FileAttributes> 0)

    let private rootDirectory path =
        DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath path))

    let private includeName node =
        result {
            match! property "include" node with
            | None -> return None
            | Some value ->
                match! stringValue value with
                | None -> return! Error "Theme include must be a filename."
                | Some relative ->
                    let name =
                        if relative.StartsWith("./", StringComparison.Ordinal) then
                            relative.Substring(2)
                        else
                            relative

                    if
                        Path.IsPathRooted name
                        || name.IndexOfAny([| '/'; '\\'; ':' |]) >= 0
                        || not (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    then
                        return! Error "Theme include must name a JSON file in the same directory."
                    else
                        return Some name
        }

    let loadFile (themesRoot: string) (filePath: string) =
        attempt (fun () ->
            let root = rootDirectory themesRoot

            let prefix = root.FullName + string Path.DirectorySeparatorChar

            let rec load depth visited (path: string) =
                result {
                    do!
                        check
                            (not (path.Split(Path.DirectorySeparatorChar) |> Array.contains ".."))
                            "Theme paths cannot traverse parent directories."

                    let path = Path.GetFullPath path
                    let file = FileInfo path

                    do!
                        check
                            (path.StartsWith(prefix, StringComparison.Ordinal)
                             && file.DirectoryName = root.FullName)
                            "Theme must be in the themes directory."

                    do! check (depth <= 4) "Theme include depth exceeds 4."
                    do! check (not (Set.contains path visited)) "Theme include cycle."
                    do! check (not (isLink root || isLink file)) "Theme paths cannot be symlinks."
                    use stream = SafeFs.openUnderRoot root.FullName file.Name
                    let bytes = BoundedIO.readOpenFile 524288 "Theme" stream

                    use doc = JsonDocument.Parse((Utf8.decode bytes).TrimStart('\uFEFF'), jsonOptions)
                    let! includeFile = includeName doc.RootElement

                    let! parent =
                        match includeFile with
                        | Some name -> load (depth + 1) (Set.add path visited) (Path.Combine(root.FullName, name))
                        | None -> Ok(empty, None, false)

                    return! readLayer parent doc.RootElement
                }

            load 0 Set.empty filePath |> Result.bind finish)

    let discover themesDirectory : CustomTheme list * string list =
        match themesDirectory with
        | None -> [], []
        | Some directory ->
            attempt (fun () ->
                let root = rootDirectory directory

                if isLink root then
                    Error "Themes directory cannot be a symlink."
                elif not root.Exists then
                    Ok([], [])
                else
                    let files = Collections.Generic.SortedSet<string>(StringComparer.Ordinal)
                    let limit = 64
                    let mutable truncated = false

                    for file in root.EnumerateFiles("*.json", SearchOption.TopDirectoryOnly) do
                        files.Add file.Name |> ignore

                        if files.Count > limit then
                            files.Remove(files.Max |> nonNull) |> ignore
                            truncated <- true

                    let diagnostics = ResizeArray<string>()

                    if truncated then
                        diagnostics.Add "Only the first 64 theme files were scanned."

                    let found = ResizeArray<CustomTheme>()
                    let ids = Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)

                    for file in files do
                        if not (file.StartsWith("_", StringComparison.Ordinal)) then
                            let id = Path.GetFileNameWithoutExtension(file).ToLowerInvariant()

                            let loaded =
                                if not (ClientTheme.validCustomId id) then
                                    Error "Reserved or invalid theme ID."
                                elif ids.Contains id then
                                    Error "Duplicate theme ID."
                                else
                                    loadFile root.FullName (Path.Combine(root.FullName, file))

                            match loaded with
                            | Ok data ->
                                ids.Add id |> ignore

                                found.Add
                                    {
                                        id = id
                                        name = defaultArg data.name id
                                        isLight = data.isLight
                                        fileName = file
                                        data = data
                                    }
                            | Error problem -> diagnostics.Add(singleLine file + ": " + problem)

                    Ok(List.ofSeq found, List.ofSeq diagnostics))
            |> function
                | Ok catalog -> catalog
                | Error reason -> [], [ reason ]

    let catalog (themes: CustomTheme list) =
        themes |> Seq.map (fun theme -> theme.id, theme) |> Map.ofSeq

    let parseArgument themes (raw: string) =
        match ClientTheme.parse (raw.Trim().ToLowerInvariant()) with
        | Ok(ClientTheme.Custom id) when not (Map.containsKey id themes) -> None
        | Ok theme -> Some theme
        | Error _ -> None
        |> ofOption
            "Unknown theme. Choose auto, dark, light, or place VS Code theme JSON files in <GALATEA_HOME>/themes/."
