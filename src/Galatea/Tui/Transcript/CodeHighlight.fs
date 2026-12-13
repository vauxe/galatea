namespace Galatea.Tui

open System
open System.Buffers
open System.Collections.Frozen
open System.Collections.Generic

/// Inline Markdown emphasis on one displayed character.
[<Flags>]
type InlineStyle =
    | None = 0
    | Strong = 1
    | Emphasis = 2
    | Strike = 4
    | Code = 8
    | Link = 16
    | Math = 32
    | TaskUnchecked = 64
    | TaskChecked = 128

/// The lexical role of a character in a code block or diff.
type TokenKind =
    | Plain = 0uy
    | Keyword = 1uy
    | Literal = 2uy
    | Comment = 3uy
    | Number = 4uy
    | TypeName = 5uy
    | Function = 6uy
    | Operator = 7uy
    | Punctuation = 8uy
    | Constant = 9uy
    | Property = 10uy
    | Added = 11uy
    | Removed = 12uy
    | Macro = 13uy
    | Variable = 14uy
    | Section = 15uy
    | Regex = 16uy
    | MdHeading = 17uy
    | MdHeadingPunctuation = 18uy
    | MdQuote = 19uy
    | MdCode = 20uy
    | MdList = 21uy
    | MdLink = 22uy
    | Hunk = 23uy
    | Meta = 24uy

/// Lexical highlighting for code blocks. It recognizes
/// comments, strings, numbers, keywords, type-like and called names, and
/// unified diff lines. It is a tokenizer, not a parser: unusual syntax may be
/// colored plainly, but text is never changed.
module CodeHighlight =
    open type TokenKind

    type Family =
        | CLike
        | ML
        | Hash
        | Sql
        | Json
        | Markup
        | Css
        | Markdown
        | Diff

    [<NoEquality; NoComparison>]
    type Language =
        {
            name: string
            family: Family
            keywords: FrozenSet<string>
            constants: FrozenSet<string>
            /// Whether a capitalized name is shown as a type.
            types: bool
        }

    /// Carried from one line to the next.
    type LineState =
        | Normal
        | MarkupTag
        | BlockComment
        | TripleString of string

    let private wordsWith (comparer: StringComparer) (text: string) =
        text.Split([| ' '; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> fun items -> items.ToFrozenSet(comparer)

    let private words = wordsWith StringComparer.Ordinal

    let private fsharp =
        words
            "abstract and as assert base begin class default delegate do done downcast downto elif else end exception extern false finally fixed for fun function global if in inherit inline interface internal lazy let match member module mutable namespace new not null of open or override private public rec return select static struct then to true try type upcast use val void when while with yield async task seq query"

    let private csharp =
        words
            "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get goto if implicit in init int interface internal is lock long namespace new null object operator out override params private protected public readonly record ref required return sbyte sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while yield"

    let private javascript =
        words
            "abstract any as async await boolean break case catch class const constructor continue debugger declare default delete do else enum export extends false finally for from function get if implements import in instanceof interface keyof let namespace never new null number of private protected public readonly return set static string super switch this throw true try type typeof undefined unknown var void while with yield"

    let private jvm =
        words
            "abstract break case catch class companion const continue data default do else enum extends extension false final finally for fun func guard if implements import in init interface internal is lateinit let new nil null object open override package private protected protocol public return sealed self static struct super suspend switch this throw throws true try val var void when where while"

    let private go =
        words
            "break case chan const continue default defer else fallthrough false for func go goto if import interface map nil package range return select struct switch true type var"

    let private rust =
        words
            "as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait true type unsafe use where while"

    let private c =
        words
            "auto bool break case catch char class const constexpr continue default define delete do double else endif enum explicit extern false float for goto if ifdef ifndef include inline int long namespace new noexcept nullptr operator pragma private protected public register return short signed sizeof static struct switch template this throw true try typedef typename union unsigned using virtual void volatile while"

    let private python =
        words
            "False None True and as assert async await break case class continue def del elif else except finally for from global if import in is lambda match nonlocal not or pass raise return self cls try while with yield"

    let private ruby =
        words
            "alias and begin break case class def defined do else elsif end ensure false for if in module next nil not or redo require rescue retry return self super then true undef unless until when while yield"

    let private shell =
        words
            "alias case cd declare do done echo elif else esac exit export false fi for function if in local readonly return select set shift source then true unset until while"

    let private powershell =
        words
            "begin break catch continue do else elseif end exit filter finally for foreach function if in param process return switch throw trap try until while"

    let private sql =
        wordsWith
            StringComparer.OrdinalIgnoreCase
            "add all alter and as asc avg begin between by case commit count create delete desc distinct drop else end exists foreign from group having in index inner insert into is join key left like limit max min not null offset on or order outer primary references right rollback select set sum table then transaction union update values view when where with"

    let private data = words "true false null yes no on off"
    let private none = words ""

    let private define name family keywords types =
        {
            name = name
            family = family
            constants =
                wordsWith
                    (if family = Sql then
                         StringComparer.OrdinalIgnoreCase
                     else
                         StringComparer.Ordinal)
                    (match name with
                     | "python" -> "True False None"
                     | "javascript" -> "true false null undefined NaN Infinity"
                     | "c" -> "true false nullptr NULL"
                     | "sql" -> "null true false"
                     | "yaml" -> "true false null True False Null TRUE FALSE NULL yes no on off"
                     | "toml" -> "true false inf nan"
                     | "go"
                     | "ruby" -> "true false nil"
                     | "rust" -> "true false"
                     | "jvm" -> "true false null nil"
                     | "fsharp"
                     | "csharp"
                     | "json" -> "true false null"
                     | _ -> "")
            keywords = keywords
            types = types
        }

    let private languages =
        [
            [ "fsharp"; "fs"; "fsx"; "fsi"; "f#" ], define "fsharp" ML fsharp true
            [ "ocaml"; "ml"; "mli" ], define "ocaml" ML fsharp true
            [ "csharp"; "cs"; "c#" ], define "csharp" CLike csharp true
            [ "javascript"; "js"; "jsx"; "mjs"; "cjs"; "typescript"; "ts"; "tsx" ],
            define "javascript" CLike javascript true
            [ "java"; "kotlin"; "kt"; "kts"; "scala"; "swift"; "dart"; "groovy" ], define "jvm" CLike jvm true
            [ "go"; "golang" ], define "go" CLike go true
            [ "rust"; "rs" ], define "rust" CLike rust true
            [ "c"; "h"; "cpp"; "c++"; "cc"; "hpp"; "cxx"; "objc"; "php" ], define "c" CLike c true
            [ "python"; "py"; "pyi" ], define "python" Hash python true
            [ "ruby"; "rb" ], define "ruby" Hash ruby true
            [ "bash"; "sh"; "shell"; "zsh"; "fish"; "console"; "shellsession" ], define "shell" Hash shell false
            [ "powershell"; "ps1"; "pwsh" ], define "powershell" Hash powershell false
            [ "yaml"; "yml" ], define "yaml" Hash data false
            [ "toml" ], define "toml" Hash (words "true false") false
            [ "ini"; "conf" ], define "ini" Hash data false
            [ "dockerfile"; "make"; "makefile"; "r" ], define "data" Hash data false
            [ "sql"; "psql"; "mysql"; "sqlite" ], define "sql" Sql sql false
            [ "json"; "jsonc"; "json5" ], define "json" Json data false
            [ "html"; "xml"; "svg"; "xaml"; "fsproj"; "csproj"; "props"; "targets"; "vue" ],
            define "markup" Markup none false
            [ "css" ], define "css" Css none false
            [ "scss"; "sass"; "less" ], define "scss" Css none false
            [ "md"; "markdown" ], define "markdown" Markdown none false
            [ "diff"; "patch" ], define "diff" Diff none false
        ]

        |> Seq.collect (fun (names, language) -> names |> Seq.map (fun name -> name, language))
        |> fun entries -> entries.ToFrozenDictionary(fst, snd, StringComparer.OrdinalIgnoreCase)

    let private languageNames = languages.GetAlternateLookup<ReadOnlySpan<char>>()
    let private infoSeparators = SearchValues.Create(" {,")
    let private punctuation = SearchValues.Create("(){}[],;.:")
    let private operators = SearchValues.Create("+-*/%=!<>|&^~?")

    /// The language named by a code fence's info string, such as "fsharp" in \`\`\`fsharp.
    let language (info: string) =
        let name = info.AsSpan().Trim().TrimStart(" {,".AsSpan())
        let separator = name.IndexOfAny(infoSeparators)
        let name = if separator < 0 then name else name.Slice(0, separator)

        match languageNames.TryGetValue name with
        | true, language -> Some language
        | _ -> None

    let private isIdentifierStart (value: char) =
        Char.IsLetter value || value = '_' || value = '$'

    let private isIdentifierPart (value: char) =
        Char.IsLetterOrDigit value || value = '_' || value = '$' || value = '\''

    let private diffLine (line: string) =
        if
            line.StartsWith("+++ ", StringComparison.Ordinal)
            || line.StartsWith("--- ", StringComparison.Ordinal)
            || line.StartsWith("diff ", StringComparison.Ordinal)
            || line.StartsWith("index ", StringComparison.Ordinal)
        then
            Meta
        elif line.StartsWith('+') then
            Added
        elif line.StartsWith('-') then
            Removed
        elif line.StartsWith("@@", StringComparison.Ordinal) then
            Hunk
        else
            Plain

    let internal listMarkerEnd (text: string) start =
        let mutable i = start

        while i < text.Length && Char.IsAsciiDigit text[i] do
            i <- i + 1

        if
            i + 1 < text.Length
            && (text[i + 1] = ' ' || text[i + 1] = '\t')
            && (if i = start then
                    "-*+".Contains text[i]
                else
                    text[i] = '.' || text[i] = ')')
        then
            i + 2
        else
            start

    let private markdown (text: string) (kinds: TokenKind array) =
        let mutable i = 0

        while i < text.Length && Char.IsWhiteSpace text[i] do
            i <- i + 1

        let start = i

        if i < text.Length then
            let markerEnd = listMarkerEnd text i

            if markerEnd > i then
                Array.Fill(kinds, MdList, i, markerEnd - i)
                i <- markerEnd
            elif text[i] = '>' then
                Array.Fill(kinds, MdQuote, i, text.Length - i)
            elif text[i] = '#' then
                while i < text.Length && text[i] = '#' do
                    i <- i + 1

                if i - start <= 6 && (i = text.Length || Char.IsWhiteSpace text[i]) then
                    Array.Fill(kinds, MdHeadingPunctuation, start, i - start)
                    Array.Fill(kinds, MdHeading, i, text.Length - i)

        let mutable label = -1
        let mutable url = false

        while i < text.Length do
            match text[i] with
            | '`' ->
                let finish = text.IndexOf('`', i + 1)
                let after = if finish < 0 then text.Length else finish + 1
                Array.Fill(kinds, MdCode, i, after - i)
                i <- after
            | '[' ->
                label <- i
                i <- i + 1
            | ']' when label >= 0 && i + 1 < text.Length && text[i + 1] = '(' ->
                Array.Fill(kinds, MdLink, label, i + 2 - label)
                label <- -1
                url <- true
                i <- i + 2
            | c when url ->
                kinds[i] <- MdLink
                url <- c <> ')'
                i <- i + 1
            | '*'
            | '_'
            | '~' ->
                kinds[i] <- Operator
                i <- i + 1
            | _ -> i <- i + 1

    /// The token of every UTF-16 position in a line, and the state after it.
    let line (language: Language) (state: LineState) (text: string) : TokenKind array * LineState =
        let kinds = Array.create text.Length Plain

        if language.family = Diff then
            Array.Fill(kinds, diffLine text)
            kinds, Normal
        elif language.family = Markdown then
            markdown text kinds
            kinds, Normal
        else
            let mark start finish kind =
                for index = max 0 start to min text.Length finish - 1 do
                    kinds[index] <- kind

            let starts (position: int) (marker: string) =
                position + marker.Length <= text.Length
                && String.CompareOrdinal(text, position, marker, 0, marker.Length) = 0

            let blockEnd =
                match language.family with
                | ML -> "*)"
                | Markup -> "-->"
                | _ -> "*/"

            let constants = language.constants.GetAlternateLookup<ReadOnlySpan<char>>()
            let keywords = language.keywords.GetAlternateLookup<ReadOnlySpan<char>>()
            let mutable state = state
            let mutable inTag = state = MarkupTag
            let mutable index = 0

            // Continue a comment or string opened on an earlier line.
            match state with
            | BlockComment ->
                let finish = text.IndexOf(blockEnd, StringComparison.Ordinal)

                if finish < 0 then
                    mark 0 text.Length Comment
                    index <- text.Length
                else
                    mark 0 (finish + blockEnd.Length) Comment
                    index <- finish + blockEnd.Length
                    state <- Normal
            | TripleString delimiter ->
                let finish = text.IndexOf(delimiter, StringComparison.Ordinal)

                if finish < 0 then
                    mark 0 text.Length Literal
                    index <- text.Length
                else
                    mark 0 (finish + delimiter.Length) Literal
                    index <- finish + delimiter.Length
                    state <- Normal
            | Normal
            | MarkupTag -> state <- Normal

            let lineComment () =
                match language.family with
                | CLike
                | ML
                | Json -> starts index "//"
                | Css -> language.name = "scss" && starts index "//"
                | Hash ->
                    text[index] = '#'
                    && not (language.name = "shell" && index > 0 && text[index - 1] = '$')
                | Sql -> starts index "--"
                | _ -> false

            let blockStart () =
                match language.family with
                | Css
                | CLike
                | Json
                | Sql -> starts index "/*"
                | ML -> starts index "(*" && not (starts index "(*)")
                | Markup -> starts index "<!--"
                | _ -> false


            let skipSpace start =
                let mutable next = start

                while next < text.Length && Char.IsWhiteSpace text[next] do
                    next <- next + 1

                next

            let firstNonSpace = skipSpace 0

            let previousNonSpace start =
                let mutable previous = start - 1

                while previous >= 0 && Char.IsWhiteSpace text[previous] do
                    previous <- previous - 1

                previous

            let keyAt start finish =
                if language.family <> Json && language.name <> "yaml" && language.name <> "toml" then
                    false
                else
                    let next = skipSpace finish

                    next < text.Length
                    && (match language.name with
                        | "json" -> text[next] = ':'
                        | "yaml" ->
                            text[next] = ':'
                            && (let previous = previousNonSpace start

                                previous < firstNonSpace
                                || (previous = firstNonSpace && text[previous] = '-')
                                || text[previous] = '{'
                                || text[previous] = ',')
                            && (next + 1 = text.Length
                                || Char.IsWhiteSpace text[next + 1]
                                || text[next + 1] = '['
                                || text[next + 1] = '{')
                        | "toml" ->
                            (text[next] = '=' || text[next] = '.')
                            && (let previous = previousNonSpace start
                                previous < firstNonSpace || text[previous] = '.')
                        | _ -> false)

            let nameEnd start =
                let mutable finish = start

                while finish < text.Length
                      && (Char.IsLetterOrDigit text[finish] || text[finish] = '_' || text[finish] = '-') do
                    finish <- finish + 1

                finish

            let shellVariables = language.name = "shell" || language.name = "powershell"

            let variableEnd position =
                let braces = starts position "${"
                let mutable i = if braces then position + 2 else position + 1

                while i < text.Length
                      && (Char.IsLetterOrDigit text[i]
                          || text[i] = '_'
                          || (language.family = Css && text[i] = '-')
                          || (language.name = "powershell" && text[i] = ':')) do
                    i <- i + 1

                if braces && i < text.Length && text[i] = '}' then
                    i + 1
                else
                    i

            let mutable cssValue = false

            let cssDeclaration start colon =
                if colon >= text.Length || text[colon] <> ':' || starts colon "::" then
                    false
                elif
                    colon + 1 = text.Length
                    || not (isIdentifierStart text[colon + 1] || text[colon + 1] = '-')
                then
                    true
                else
                    let previous = previousNonSpace start
                    let afterDelimiter = previous >= 0 && (text[previous] = '{' || text[previous] = ';')

                    if previous >= 0 && not afterDelimiter && kinds[previous] <> Comment then
                        false
                    else
                        // A compact declaration and a pseudo-class both start with name:name.
                        let boundary = text.AsSpan(colon + 1).IndexOfAny('{', ';', '}')

                        if boundary < 0 then
                            afterDelimiter
                        else
                            text[colon + 1 + boundary] <> '{'

            while index < text.Length do
                let value = text[index]

                if lineComment () then
                    mark index text.Length Comment
                    index <- text.Length
                elif blockStart () then
                    let finish = text.IndexOf(blockEnd, index + 2, StringComparison.Ordinal)

                    if finish < 0 then
                        mark index text.Length Comment
                        index <- text.Length
                        state <- BlockComment
                    else
                        mark index (finish + blockEnd.Length) Comment
                        index <- finish + blockEnd.Length
                elif
                    (value = '"'
                     && (starts index "\"\"\"")
                     && (language.family = ML || language.family = Hash))
                    || (value = '\'' && starts index "'''" && language.family = Hash)
                then
                    let delimiter = if value = '"' then "\"\"\"" else "'''"
                    let finish = text.IndexOf(delimiter, index + 3, StringComparison.Ordinal)

                    if finish < 0 then
                        mark index text.Length Literal
                        index <- text.Length
                        state <- TripleString delimiter
                    else
                        mark index (finish + 3) Literal
                        index <- finish + 3
                elif
                    value = '"'
                    || (value = '`' && language.family = CLike)
                    || (value = '\''
                        && language.family <> ML
                        && not (index > 0 && isIdentifierPart text[index - 1]))
                    || (value = '\''
                        && language.family = ML
                        && index + 2 < text.Length
                        && (text[index + 2] = '\'' || (text[index + 1] = '\\' && index + 3 < text.Length)))
                then
                    // A string runs to its closing quote on this line; backslashes escape.
                    let mutable finish = index + 1

                    while finish < text.Length && text[finish] <> value do
                        finish <- finish + (if text[finish] = '\\' then 2 else 1)

                    let finish = min text.Length (finish + 1)

                    let key = keyAt index finish
                    mark index finish (if key then Property else Literal)

                    if shellVariables && value = '"' then
                        let mutable i = index + 1

                        while i < finish do
                            if text[i] = '$' then
                                let after = variableEnd i
                                mark i after Variable
                                i <- after
                            elif text[i] = (if language.name = "powershell" then '`' else '\\') then
                                i <- i + 2
                            else
                                i <- i + 1

                    index <- finish
                elif
                    index = firstNonSpace
                    && value = '['
                    && (language.name = "ini" || language.name = "toml")
                then
                    let doubleBracket = starts index "[["
                    let close = if doubleBracket then "]]" else "]"
                    let finish = text.IndexOf(close, index + close.Length, StringComparison.Ordinal)

                    if finish >= 0 then
                        mark index (finish + close.Length) Section
                        index <- finish + close.Length
                    else
                        kinds[index] <- Punctuation
                        index <- index + 1
                elif
                    (value = '@'
                     && (language.name = "python"
                         || language.name = "javascript"
                         || language.name = "jvm"))
                    || (language.name = "yaml" && (value = '&' || value = '*'))
                then
                    let finish = nameEnd (index + 1)
                    mark index finish (if finish > index + 1 then Macro else Operator)
                    index <- finish
                elif value = '$' && (shellVariables || language.family = Css) then
                    let finish = variableEnd index

                    if language.family = Css then
                        cssValue <- cssValue || cssDeclaration index (skipSpace finish)

                    mark index finish Variable
                    index <- finish
                elif language.family = Css && starts index "--" then
                    let finish = nameEnd (index + 2)
                    cssValue <- cssValue || cssDeclaration index (skipSpace finish)
                    mark index finish Variable
                    index <- finish
                elif language.family = Css && (value = '#' || value = '.') then
                    let finish = nameEnd (index + 1)
                    mark index finish (if cssValue && value = '#' then Regex else TypeName)
                    index <- finish
                elif
                    language.name = "javascript"
                    && value = '/'
                    && (let prev = previousNonSpace index in prev < 0 || "=(:,[!;".Contains text[prev])
                then
                    let mutable finish = index + 1
                    let mutable closed = false
                    let mutable inClass = false

                    while finish < text.Length && not closed do
                        match text[finish] with
                        | '\\' -> finish <- min text.Length (finish + 2)
                        | c ->
                            if c = '[' then
                                inClass <- true
                            elif c = ']' then
                                inClass <- false
                            elif c = '/' && not inClass then
                                closed <- true

                            finish <- finish + 1

                    while closed && finish < text.Length && Char.IsAsciiLetter text[finish] do
                        finish <- finish + 1

                    mark index finish Regex
                    index <- finish
                elif Char.IsDigit value && not (index > 0 && isIdentifierPart text[index - 1]) then
                    let mutable finish = index

                    while finish < text.Length
                          && (Char.IsLetterOrDigit text[finish] || text[finish] = '_' || text[finish] = '.') do
                        finish <- finish + 1

                    mark index finish (if keyAt index finish then Property else Number)
                    index <- finish
                elif language.family = Markup && value = '<' then
                    // A tag name, then attribute names up to the closing bracket.
                    let mutable finish = index + 1

                    if
                        finish < text.Length
                        && (text[finish] = '/' || text[finish] = '?' || text[finish] = '!')
                    then
                        finish <- finish + 1

                    let nameStart = finish

                    while finish < text.Length
                          && (isIdentifierPart text[finish] || text[finish] = ':' || text[finish] = '-') do
                        finish <- finish + 1

                    mark index nameStart Punctuation
                    mark nameStart finish Keyword
                    inTag <- true
                    index <- finish
                elif isIdentifierStart value then
                    let mutable finish = index + 1

                    while finish < text.Length
                          && (isIdentifierPart text[finish]
                              || ((language.family = Markup
                                   || language.family = Css
                                   || language.name = "yaml"
                                   || language.name = "toml")
                                  && text[finish] = '-')
                              || (language.family = Markup && text[finish] = ':')) do
                        finish <- finish + 1

                    let word = text.AsSpan(index, finish - index)
                    let mutable next = finish

                    while next < text.Length && Char.IsWhiteSpace text[next] do
                        next <- next + 1

                    let kind =
                        if language.family = Markup then
                            if inTag && next < text.Length && text[next] = '=' then
                                Property
                            else
                                Plain
                        elif language.name = "rust" && word.SequenceEqual("unsafe".AsSpan()) then
                            Removed
                        elif
                            language.name = "rust"
                            && finish < text.Length
                            && text[finish] = '!'
                            && not (starts finish "!=")
                        then
                            finish <- finish + 1
                            Macro
                        elif language.family = Css then
                            if cssDeclaration index next then
                                cssValue <- true
                                Property
                            elif cssValue || (index = firstNonSpace && next < text.Length && text[next] = ';') then
                                Literal
                            else
                                TypeName
                        elif keyAt index finish then
                            Property
                        elif constants.Contains word then
                            Constant
                        elif keywords.Contains word then
                            Keyword
                        elif next < text.Length && text[next] = '(' && language.family <> Json then
                            Function
                        elif language.types && Char.IsUpper word[0] then
                            TypeName
                        elif
                            (language.name = "data" || language.name = "ini")
                            && next < text.Length
                            && (text[next] = ':' || text[next] = '=')
                            && index = firstNonSpace
                        then
                            TypeName
                        else
                            Plain

                    mark index finish kind
                    index <- finish
                else
                    if language.family <> Markup || inTag then
                        if
                            punctuation.Contains value
                            || (language.family = Markup && (value = '>' || value = '/'))
                        then
                            kinds[index] <- Punctuation
                        elif operators.Contains value then
                            kinds[index] <- Operator

                    if language.family = Css && (value = ';' || value = '{' || value = '}') then
                        cssValue <- false

                    if language.family = Markup && value = '>' then
                        inTag <- false

                    index <- index + 1

            kinds, (if inTag && state = Normal then MarkupTag else state)
