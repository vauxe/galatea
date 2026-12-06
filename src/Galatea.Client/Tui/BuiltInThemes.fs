namespace Galatea.Tui

module internal BuiltInThemes =
    let private colors =
        [
            "button.background", "#006E73", "#E8868C"
            "button.foreground", "#FCF8F0", "#FFF5E0"
            "charts.blue", "#1565C0", "#1565C0"
            "charts.green", "#00E676", "#009536"
            "charts.orange", "#FF9900", "#C56B00"
            "charts.purple", "#884499", "#884499"
            "charts.red", "#F50057", "#F50057"
            "charts.yellow", "#FFD700", "#A38100"
            "chat.checkpointSeparator", "#39C5BB25", "#4E9CA125"
            "chat.editedFileForeground", "#27F1FC", "#5849CB"
            "chat.slashCommandBackground", "#95DFDB25", "#00717F25"
            "chat.slashCommandForeground", "#95DFDB", "#00717F"
            "descriptionForeground", "#BDD7D9", "#646A6D"
            "diffEditor.insertedLineBackground", "#8AF9B425", "#00B88725"
            "diffEditor.removedLineBackground", "#FF88B125", "#F52A5A25"
            "editor.background", "#1A1F24", "#F5F0E2"
            "editor.findMatchBackground", "#F0CD7B40", "#B7763040"
            "editor.findMatchHighlightBackground", "#95DFDB40", "#00717F40"
            "editor.foreground", "#DEE8F2", "#753826"
            "editor.selectionBackground", "#81D4FA40", "#3B97C040"
            "editorCursor.background", "#141618", "#FEFAF0"
            "editorCursor.foreground", "#FF8CD9", "#F06B79"
            "editorIndentGuide.background1", "#4D565F40", "#5BAEB340"
            "editorIndentGuide.background2", "#5D677140", "#A683BC40"
            "editorIndentGuide.background3", "#6E788240", "#C28AB540"
            "editorIndentGuide.background4", "#7F899440", "#65A57C40"
            "editorIndentGuide.background5", "#909BA740", "#B6A97840"
            "editorIndentGuide.background6", "#A2ADB940", "#8F94C240"
            "editorInfo.foreground", "#C7DCFF", "#008595"
            "editorInlayHint.foreground", "#BDD7D9", "#646A6D"
            "editorWarning.foreground", "#F0CD7B", "#B04C00"
            "editorWidget.background", "#2A3035", "#C7E1EE"
            "errorForeground", "#FF8FEF", "#A30014"
            "gauge.errorForeground", "#FF8FEF", "#A30014"
            "gauge.foreground", "#C7DCFF", "#008595"
            "gauge.warningForeground", "#F0CD7B", "#B04C00"
            "gitDecoration.addedResourceForeground", "#8AF9B4", "#007954"
            "input.placeholderForeground", "#82A2A3", "#978F8D"
            "keybindingLabel.background", "#39C5BB15", "#4E9CA115"
            "keybindingLabel.foreground", "#DEE8F2", "#753826"
            "list.filterMatchBackground", "#F0CD7B25", "#B04C0025"
            "list.highlightForeground", "#95DFDB", "#00717F"
            "list.hoverBackground", "#39C5BB40", "#4E9CA140"
            "list.inactiveSelectionBackground", "#81D4FA25", "#3B97C025"
            "markdownAlert.caution.foreground", "#FF97CD", "#A4004F"
            "markdownAlert.important.foreground", "#FBB7FF", "#950083"
            "markdownAlert.note.foreground", "#27F1FC", "#005AB3"
            "markdownAlert.tip.foreground", "#73F7A9", "#008100"
            "markdownAlert.warning.foreground", "#FFC492", "#764A00"
            "panel.border", "#39C5BB80", "#4E9CA180"
            "scmGraph.foreground1", "#33CCBB", "#008072"
            "scmGraph.foreground2", "#96B6FF", "#4455DD"
            "scmGraph.foreground3", "#88DD44", "#5DA808"
            "scmGraph.foreground4", "#EE1166", "#EE1166"
            "scmGraph.foreground5", "#FF9900", "#C56B00"
            "settings.headerForeground", "#95DFDB", "#00717F"
            "sideBar.background", "#23282D", "#D5EAF4"
            "terminalCursor.foreground", "#FF8CD9", "#F06B79"
            "textLink.foreground", "#84CCC8", "#006679"
            "tree.indentGuidesStroke", "#8FBF6825", "#8FBF6825"
            "widget.border", "#39C5BB25", "#4E9CA125"
        ]

    let private scopes =
        [
            "comment", "#8DC6B6", "#578F92"
            "constant.language", "#96E0FF", "#0058A3"
            "constant.numeric", "#A8DEFF", "#0058A3"
            "entity.name.function", "#FFC39B", "#896700"
            "entity.name.section.group-title.ini", "#E9D27B", "#346900"
            "entity.name.type", "#C9D0FF", "#8B12BA"
            "keyword.control", "#66F3D3", "#007284"
            "keyword.operator", "#FFB7FF", "#B80067"
            "keyword.other.unsafe.rust", "#FF97CD", "#C70025"
            "markup.heading", "#FFC492", "#764A00"
            "markup.inline.raw", "#27F1FC", "#005AB3"
            "markup.list", "#8DF0B1", "#007C56"
            "markup.quote", "#69EBF3", "#005D9F"
            "markup.table", "#7AD7C0", "#00878E"
            "meta.decorator", "#F5C1FF", "#A90095"
            "punctuation.definition.heading.markdown", "#FFCAA1", "#704E00"
            "punctuation.separator", "#7AD7C0", "#00878E"
            "string", "#BCE498", "#00791B"
            "string.regexp", "#B7E888", "#00791B"
            "variable.other.normal.shell", "#27F1FC", "#5849CB"
            "variable.other.property", "#FFBECD", "#AA4200"
        ]

    let private seed light : VsCodeTheme.ThemeData =
        let palette rows =
            rows
            |> List.map (fun (key, dark, pale) ->
                key,
                (VsCodeTheme.tryHex (if light then pale else dark)
                 |> Result.defaultWith invalidOp))
            |> Map.ofList

        {
            isLight = light
            name = None
            colors = palette colors
            scopes = palette scopes
            globalForeground = None
            globalBackground = None
            semanticTokens = Map.empty
        }

    let dark = seed false
    let light = seed true
