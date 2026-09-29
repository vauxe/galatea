namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO

/// Inline Markdown emphasis on one displayed character.
[<Flags>]
type InlineStyle =
    | None = 0
    | Strong = 1
    | Emphasis = 2
    | Strike = 4
    | Code = 8
    | Link = 16

/// The lexical role of a character in a code block or diff.
type TokenKind =
    | Plain
    | Keyword
    | Literal
    | Comment
    | Number
    | TypeName
    | Function
    | Added
    | Removed
    | Hunk
    | Meta

/// Lexical highlighting for code blocks and file previews. It recognizes
/// comments, strings, numbers, keywords, type-like and called names, and
/// unified diff lines. It is a tokenizer, not a parser: unusual syntax may be
/// colored plainly, but text is never changed.
module CodeHighlight =
    type Family =
        | CLike
        | ML
        | Hash
        | Sql
        | Json
        | Markup
        | Diff

    type Language =
        {
            Name: string
            Family: Family
            Keywords: HashSet<string>
            /// Whether a capitalized name is shown as a type.
            Types: bool
        }

    /// Carried from one line to the next.
    type LineState =
        | Normal
        | BlockComment
        | TripleString of string

    let private words (text: string) =
        HashSet<string>(text.Split([| ' '; '\n' |], StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal)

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
            "False None True and as assert async await break case class continue def del elif else except finally for from global if import in is lambda match nonlocal not or pass raise return self try while with yield"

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
        HashSet<string>(
            (words
                "add all alter and as asc avg begin between by case commit count create delete desc distinct drop else end exists foreign from group having in index inner insert into is join key left like limit max min not null offset on or order outer primary references right rollback select set sum table then transaction union update values view when where with")
            :> seq<string>,
            StringComparer.OrdinalIgnoreCase
        )

    let private data = words "true false null yes no on off"
    let private none = words ""

    let private define name family keywords types =
        { Name = name
          Family = family
          Keywords = keywords
          Types = types }

    let private languages =
        [ [ "fsharp"; "fs"; "fsx"; "fsi"; "f#" ], define "fsharp" ML fsharp true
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
          [ "yaml"; "yml"; "toml"; "ini"; "conf"; "dockerfile"; "make"; "makefile"; "r" ], define "data" Hash data false
          [ "sql"; "psql"; "mysql"; "sqlite" ], define "sql" Sql sql false
          [ "json"; "jsonc"; "json5" ], define "json" Json data false
          [ "html"; "xml"; "svg"; "xaml"; "fsproj"; "csproj"; "props"; "targets"; "vue" ],
          define "markup" Markup none false
          [ "diff"; "patch" ], define "diff" Diff none false ]

    /// The language named by a code fence's info string, such as "fsharp" in ```fsharp.
    let language (info: string) =
        let name =
            info.Trim().Split([| ' '; '{'; ',' |], StringSplitOptions.RemoveEmptyEntries)

        if name.Length = 0 then
            None
        else
            let name = name[0].ToLowerInvariant()

            languages
            |> List.tryFind (fun (names, _) -> List.contains name names)
            |> Option.map snd

    /// The language for a file path, from its name or extension.
    let forPath (path: string) =
        let name =
            (Path.GetFileName path |> Option.ofObj |> Option.defaultValue "").ToLowerInvariant()

        match name with
        | "dockerfile"
        | "makefile" -> language name
        | _ ->
            let extension =
                (Path.GetExtension name |> Option.ofObj |> Option.defaultValue "").TrimStart('.')

            if extension = "" then None else language extension

    /// Whether text reads as a unified diff.
    let isDiff (text: string) =
        text.StartsWith("diff --git", StringComparison.Ordinal)
        || text.StartsWith("--- ", StringComparison.Ordinal)
        || text.StartsWith("@@ ", StringComparison.Ordinal)
        || text.Contains("\n@@ ", StringComparison.Ordinal)

    let diffLanguage = define "diff" Diff none false

    let private isIdentifierStart (value: char) =
        Char.IsLetter value || value = '_' || value = '$'

    let private isIdentifierPart (value: char) =
        Char.IsLetterOrDigit value || value = '_' || value = '$' || value = '\''

    let private diffLine (line: string) =
        if
            line.StartsWith("+++", StringComparison.Ordinal)
            || line.StartsWith("---", StringComparison.Ordinal)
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

    /// The token of every UTF-16 position in a line, and the state after it.
    let line (language: Language) (state: LineState) (text: string) : TokenKind array * LineState =
        let kinds = Array.create text.Length Plain

        if language.Family = Diff then
            Array.Fill(kinds, diffLine text)
            kinds, Normal
        else
            let mark start finish kind =
                for index = max 0 start to min text.Length finish - 1 do
                    kinds[index] <- kind

            let starts (position: int) (marker: string) =
                position + marker.Length <= text.Length
                && String.CompareOrdinal(text, position, marker, 0, marker.Length) = 0

            let blockEnd =
                match language.Family with
                | ML -> "*)"
                | Markup -> "-->"
                | _ -> "*/"

            let mutable state = state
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
            | Normal -> ()

            let lineComment () =
                match language.Family with
                | CLike
                | ML
                | Json -> starts index "//"
                | Hash ->
                    text[index] = '#'
                    && not (language.Name = "shell" && index > 0 && text[index - 1] = '$')
                | Sql -> starts index "--"
                | _ -> false

            let blockStart () =
                match language.Family with
                | CLike
                | Json
                | Sql -> starts index "/*"
                | ML -> starts index "(*" && not (starts index "(*)")
                | Markup -> starts index "<!--"
                | _ -> false

            let mutable previousWord = ""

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
                     && (language.Family = ML || language.Family = Hash))
                    || (value = '\'' && starts index "'''" && language.Family = Hash)
                then
                    let delimiter = text.Substring(index, 3)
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
                    || (value = '`' && language.Family = CLike)
                    || (value = '\''
                        && language.Family <> ML
                        && language.Family <> Markup
                        && not (index > 0 && isIdentifierPart text[index - 1]))
                    || (value = '\''
                        && language.Family = ML
                        && index + 2 < text.Length
                        && (text[index + 2] = '\'' || (text[index + 1] = '\\' && index + 3 < text.Length)))
                then
                    // A string runs to its closing quote on this line; backslashes escape.
                    let mutable finish = index + 1

                    while finish < text.Length && text[finish] <> value do
                        finish <- finish + (if text[finish] = '\\' then 2 else 1)

                    let finish = min text.Length (finish + 1)

                    let key =
                        language.Family = Json
                        && (let rest = text.Substring(finish).TrimStart()
                            rest.StartsWith(':'))

                    mark index finish (if key then TypeName else Literal)
                    index <- finish
                elif Char.IsDigit value && not (index > 0 && isIdentifierPart text[index - 1]) then
                    let mutable finish = index

                    while finish < text.Length
                          && (Char.IsLetterOrDigit text[finish] || text[finish] = '_' || text[finish] = '.') do
                        finish <- finish + 1

                    mark index finish Number
                    index <- finish
                elif language.Family = Markup && value = '<' then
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

                    mark nameStart finish Keyword
                    index <- finish
                elif isIdentifierStart value then
                    let mutable finish = index + 1

                    while finish < text.Length
                          && (isIdentifierPart text[finish]
                              || (language.Family = Markup && text[finish] = '-')) do
                        finish <- finish + 1

                    let word = text.Substring(index, finish - index)
                    let mutable next = finish

                    while next < text.Length && text[next] = ' ' do
                        next <- next + 1

                    let kind =
                        if language.Family = Markup then
                            if next < text.Length && text[next] = '=' then
                                TypeName
                            else
                                Plain
                        elif language.Keywords.Contains word then
                            Keyword
                        elif next < text.Length && text[next] = '(' && language.Family <> Json then
                            Function
                        elif language.Types && Char.IsUpper word[0] then
                            TypeName
                        elif
                            language.Family = Hash
                            && language.Name = "data"
                            && next < text.Length
                            && (text[next] = ':' || text[next] = '=')
                            && text.Substring(0, index).Trim() = ""
                        then
                            TypeName
                        else
                            Plain

                    mark index finish kind
                    previousWord <- word
                    index <- finish
                else
                    index <- index + 1

            kinds, state
