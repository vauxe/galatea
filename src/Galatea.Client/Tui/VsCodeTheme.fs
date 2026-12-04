namespace Galatea.Tui

open System
open System.IO
open System.Text.Json
open Galatea.Terminal
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module VsCodeTheme =
    type Swatch = { Color: Color; Alpha: float }

    let hex (value: string) =
        let invalid () =
            raise (FormatException("Invalid hexadecimal theme color."))

        if String.IsNullOrEmpty value || value[0] <> '#' then
            invalid ()

        let channel index =
            let digit position =
                match value[position] with
                | c when c >= '0' && c <= '9' -> int c - int '0'
                | c when c >= 'a' && c <= 'f' -> int c - int 'a' + 10
                | c when c >= 'A' && c <= 'F' -> int c - int 'A' + 10
                | _ -> invalid ()

            if value.Length <= 5 then
                byte (17 * digit (1 + index))
            else
                byte (16 * digit (1 + index * 2) + digit (2 + index * 2))

        match value.Length with
        | 4
        | 5
        | 7
        | 9 ->
            {
                Color = Rgb(channel 0, channel 1, channel 2)
                Alpha =
                    if value.Length = 5 || value.Length = 9 then
                        float (channel 3) / 255.
                    else
                        1.
            }
        | _ -> invalid ()

    let composite background swatch =
        ColorPalette.blend background swatch.Color swatch.Alpha

    type ThemeData =
        {
            IsLight: bool
            Name: string option
            Colors: Map<string, Swatch>
            Scopes: Map<string, Swatch>
            GlobalForeground: Swatch option
            GlobalBackground: Swatch option
            SemanticTokens: Map<string, Swatch>
        }

    type CustomTheme =
        {
            Id: string
            Name: string
            IsLight: bool
            FileName: string
            Data: ThemeData
        }

    let private empty =
        {
            IsLight = false
            Name = None
            Colors = Map.empty
            Scopes = Map.empty
            GlobalForeground = None
            GlobalBackground = None
            SemanticTokens = Map.empty
        }

    let private property (name: string) (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.Object ->
            match StrictJson.uniqueProperty name element with
            | Ok value -> ValueOption.toOption value
            | Error reason -> raise (FormatException reason)
        | _ -> None

    let private stringValue (element: JsonElement) =
        if element.ValueKind = JsonValueKind.String then
            match StrictJson.text element with
            | Some text when String.IsNullOrWhiteSpace text -> None
            | Some text -> Some text
            | None -> raise (FormatException "Invalid Unicode in theme JSON.")
        else
            None

    let private singleLine (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c || c = '\u2028' || c = '\u2029'))
        |> Seq.toArray
        |> String
        |> _.Trim()

    let private foreground rule =
        property "foreground" rule |> Option.bind stringValue

    let private overlay key read root initial =
        match property key root with
        | None -> initial
        | Some fields when fields.ValueKind = JsonValueKind.Object ->
            (initial, fields.EnumerateObject())
            ||> Seq.fold (fun colors field ->
                if not (StrictJson.validPropertyName field) then
                    raise (FormatException "Invalid Unicode in theme key.")

                match read field.Value with
                | None -> colors
                | Some value -> Map.add field.Name (hex value) colors)
        | _ -> raise (FormatException(key + " must be an object."))

    // Keep declared polarity separate until the final child has overridden the canvas.
    let private readLayer (parent, kind, hasTokens) (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            raise (FormatException("Expected a theme object."))

        let colors = overlay "colors" stringValue root parent.Colors

        let semantic =
            overlay
                "semanticTokenColors"
                (fun field -> stringValue field |> Option.orElseWith (fun () -> foreground field))
                root
                parent.SemanticTokens

        let tokens = property "tokenColors" root
        let mutable scopes = parent.Scopes
        let mutable globalFg = parent.GlobalForeground
        let mutable globalBg = parent.GlobalBackground

        match tokens with
        | Some rules when rules.ValueKind = JsonValueKind.Array ->
            for rule in rules.EnumerateArray() do
                match property "settings" rule with
                | None -> ()
                | Some settings ->
                    let fg = foreground settings |> Option.map hex

                    match property "scope" rule with
                    | None ->
                        globalFg <- Option.orElse globalFg fg

                        globalBg <-
                            property "background" settings
                            |> Option.bind stringValue
                            |> Option.map hex
                            |> Option.orElse globalBg
                    | Some scope ->
                        match fg with
                        | None -> ()
                        | Some swatch ->
                            let selectors =
                                if scope.ValueKind = JsonValueKind.Array then
                                    scope.EnumerateArray() :> seq<_>
                                else
                                    Seq.singleton scope

                            for text in Seq.choose stringValue selectors do
                                for selector in
                                    text.Split(
                                        ',',
                                        StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries
                                    ) do
                                    scopes <- scopes.Add(selector, swatch)
        | Some _ -> raise (FormatException("tokenColors must be an array."))
        | None -> ()

        let kind =
            match property "type" root with
            | None -> kind
            | Some value ->
                match stringValue value with
                | Some("dark" | "hcDark" | "hc-black") -> Some false
                | Some("light" | "hcLight" | "hc-light") -> Some true
                | _ -> raise (FormatException("Invalid theme type."))

        let name =
            property "name" root
            |> Option.bind stringValue
            |> Option.map singleLine
            |> Option.filter ((<>) "")

        { parent with
            Name = Option.orElse parent.Name name
            Colors = colors
            Scopes = scopes
            SemanticTokens = semantic
            GlobalForeground = globalFg
            GlobalBackground = globalBg
        },
        kind,
        hasTokens || tokens.IsSome

    let private finish (data, kind, hasTokens) =
        if
            not (
                hasTokens
                || not data.SemanticTokens.IsEmpty
                || data.Colors.ContainsKey "editor.background"
                || data.Colors.ContainsKey "editor.foreground"
            )
        then
            Error "Missing editor.background, editor.foreground, tokenColors or semanticTokenColors."
        else
            let light =
                kind
                |> Option.defaultWith (fun () ->
                    data.Colors.TryFind "editor.background"
                    |> Option.orElse data.GlobalBackground
                    |> Option.exists (fun bg ->
                        ColorPalette.contrast (Rgb(0uy, 0uy, 0uy)) bg.Color >
                            ColorPalette.contrast (Rgb(255uy, 255uy, 255uy)) bg.Color))

            Ok { data with IsLight = light }

    let private jsonOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    let private attempt work =
        try
            work ()
        with
        | :? JsonException as ex -> Error $"Invalid JSON at line {ex.LineNumber}."
        | :? ArgumentException
        | :? FormatException
        | :? InvalidDataException
        | :? IOException
        | :? UnauthorizedAccessException
        | :? NotSupportedException as ex -> Error(singleLine ex.Message)

    let parse (json: string) =
        attempt (fun () ->
            use doc = JsonDocument.Parse(json, jsonOptions)
            readLayer (empty, None, false) doc.RootElement |> finish)

    let rec tryToken data (scope: string) =
        match data.Scopes.TryFind scope with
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
        || (info.Exists && info.Attributes.HasFlag FileAttributes.ReparsePoint)

    let private rootDirectory path =
        DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath path))

    let private includeName node =
        match property "include" node with
        | None -> Ok None
        | Some value ->
            match stringValue value with
            | None -> Error "Theme include must be a filename."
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
                    Error "Theme include must name a JSON file in the same directory."
                else
                    Ok(Some name)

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
                    use stream = BoundedIO.openDirectChild file
                    let bytes = BoundedIO.readOpenFile 524288 "Theme" stream

                    use doc = JsonDocument.Parse((Utf8.decode bytes).TrimStart('\uFEFF'), jsonOptions)
                    let! includeFile = includeName doc.RootElement

                    let! parent =
                        match includeFile with
                        | Some name -> load (depth + 1) (Set.add path visited) (Path.Combine(root.FullName, name))
                        | None -> Ok(empty, None, false)

                    return readLayer parent doc.RootElement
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
                                        Id = id
                                        Name = defaultArg data.Name id
                                        IsLight = data.IsLight
                                        FileName = file
                                        Data = data
                                    }
                            | Error problem -> diagnostics.Add(singleLine file + ": " + problem)

                    Ok(List.ofSeq found, List.ofSeq diagnostics))
            |> function
                | Ok catalog -> catalog
                | Error reason -> [], [ reason ]

    let catalog (themes: CustomTheme list) =
        themes |> Seq.map (fun theme -> theme.Id, theme) |> Map.ofSeq

    let parseArgument themes (raw: string) =
        match ClientTheme.parse (raw.Trim().ToLowerInvariant()) with
        | Ok(ClientTheme.Custom id) when not (Map.containsKey id themes) -> None
        | Ok theme -> Some theme
        | Error _ -> None
        |> ofOption
            "Unknown theme. Choose auto, dark, light, or place VS Code theme JSON files in <GALATEA_HOME>/themes/."
