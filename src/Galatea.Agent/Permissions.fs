namespace Galatea.Agent

open System
open System.Buffers
open System.Collections.Frozen
open System.IO
open System.Net
open System.Net.Sockets
open System.Text.RegularExpressions

/// What a tool does, as permission modes see it.
[<RequireQualifiedAccess>]
type ToolKind =
    | Read
    | ReadWithoutWorkspace
    | Edit
    | Shell
    | Agent
    /// Harness operations such as asking the user or stopping a task.
    | Harness
    /// Configured external services such as MCP tools.
    | External

[<RequireQualifiedAccess>]
type CommandScope =
    | OfflineSandbox
    | NetworkSandbox
    | Unsandboxed

/// What a call acts on, extracted by its tool adapter.
[<RequireQualifiedAccess>]
type Target =
    | Path of string
    | Command of scope: CommandScope * command: string
    | Url of string
    | Nothing

type Subject =
    {
        tool: string
        kind: ToolKind
        target: Target
    }

/// `Tool` or `Tool(pattern)`. Path patterns use `**` and `*`; `//` is absolute, `~/` is the
/// home directory, and other patterns are relative to the working directory.
/// Command patterns use `*` for any text.
type Rule =
    { tool: string; pattern: string option }

type Rules =
    {
        deny: Rule list
        ask: Rule list
        allow: Rule list
    }

/// Where relative paths and `~/` patterns resolve. Reads inside the working directory or the
/// Session's own storage directory (task outputs, saved results) need no prompt.
type Scope =
    {
        directory: string option
        sessionDirectory: string
        projectMemory: string option
        worktreeRoot: string option
        readablePaths: string list
        /// Outside Bypass, reads require one-time root approval. Children cannot read these paths.
        deniedPaths: string list
        extraDirs: ExtraDir list
        /// Read-only bindings remain restrictive when unavailable as grants.
        readOnlyExtraPaths: string list
        protectedPaths: string list
        home: string
    }

[<RequireQualifiedAccess>]
type Decision =
    | Allow
    | Deny of string
    | Ask
    /// `Auto` mode: no rule decides, so a classifier request decides.
    | Classify

module Rule =
    let parse (text: string) =
        let text = text.Trim()
        let open' = text.IndexOf '('

        if text = "" then
            Error "A permission rule cannot be empty."
        elif open' < 0 then
            Ok { tool = text; pattern = None }
        elif not (text.EndsWith(")", StringComparison.Ordinal)) || open' = 0 then
            Error $"Permission rule '%s{text}' must be Tool or Tool(pattern)."
        else
            Ok
                {
                    tool = text.Substring(0, open')
                    pattern = Some(text.Substring(open' + 1, text.Length - open' - 2))
                }

module Permissions =
    let empty = { deny = []; ask = []; allow = [] }

    /// The text form that `Rule.parse` reads.
    let format (rule: Rule) =
        match rule.pattern with
        | None -> rule.tool
        | Some pattern -> $"%s{rule.tool}(%s{pattern})"

    /// Glob matching. With `pathSegments`, `*` stops at `/` and `**` crosses it.
    let glob pathSegments (pattern: string) (text: string) =
        if not (pattern.Contains '*') then
            String.Equals(pattern, text, StringComparison.Ordinal)
        else
            // reachable[i] means the pattern so far matches the first i characters of text.
            let reachable = Array.zeroCreate<bool>(text.Length + 1)
            reachable[0] <- true
            let mutable p = 0

            while p < pattern.Length do
                let c = pattern[p]
                p <- p + 1

                if c = '*' then
                    let crosses = p < pattern.Length && pattern[p] = '*'

                    while p < pattern.Length && pattern[p] = '*' do
                        p <- p + 1

                    for i = 1 to text.Length do
                        reachable[i] <-
                            reachable[i]
                            || (reachable[i - 1] && (crosses || not pathSegments || text[i - 1] <> '/'))
                else
                    for i = text.Length downto 1 do
                        reachable[i] <- reachable[i - 1] && text[i - 1] = c

                    reachable[0] <- false

            reachable[text.Length]

    let private parseIp (host: string) =
        match IPAddress.TryParse(host.Trim('[', ']').TrimEnd('.')) with
        | true, NonNull ip -> Some ip
        | _ -> None

    let urlHost (uri: Uri) =
        match parseIp uri.IdnHost with
        | Some ip when ip.IsIPv4MappedToIPv6 -> ip.MapToIPv4().ToString()
        | Some ip when ip.AddressFamily = AddressFamily.InterNetworkV6 -> "[" + ip.ToString() + "]"
        | Some ip -> ip.ToString()
        | None -> uri.IdnHost.ToLowerInvariant().TrimEnd('.')

    let private validHostSpelling (authority: string) (uri: Uri) =
        let rawHost =
            if authority.StartsWith '[' then
                authority.Substring(0, authority.IndexOf(']') + 1)
            else
                let port = authority.IndexOf ':'
                if port < 0 then authority else authority.Substring(0, port)

        match parseIp rawHost, parseIp uri.IdnHost with
        | None, None ->
            uri.HostNameType <> UriHostNameType.IPv4
            && uri.HostNameType <> UriHostNameType.IPv6
        | Some ip, Some parsed when ip.Equals parsed && ip.AddressFamily = AddressFamily.InterNetworkV6 ->
            rawHost.StartsWith '['
            && not ip.IsIPv4MappedToIPv6
            && not (rawHost.Contains '%')
        | Some ip, Some parsed when ip.Equals parsed -> rawHost = ip.ToString()
        | _ -> false

    let tryHttpUri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, NonNull uri when
            (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
            && value.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
            && not (String.IsNullOrEmpty uri.IdnHost)
            && uri.UserInfo = ""
            ->
            // Uri normalizes empty user information away. Check the original authority too.
            let start = uri.Scheme.Length + 3
            let ending = value.IndexOfAny([| '/'; '?'; '#' |], start)

            let authority =
                if ending < 0 then
                    value.Substring start
                else
                    value.Substring(start, ending - start)

            if
                authority <> ""
                && not (
                    authority.Contains '@'
                    || authority.Contains '\\'
                    || Seq.exists Char.IsWhiteSpace authority
                )
                && urlHost uri <> ""
                && validHostSpelling authority uri
            then
                Some uri
            else
                None
        | _ -> None

    let private repeatedSlashes =
        Regex("/{2,}", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

    let private urlPath (uri: Uri) =
        repeatedSlashes.Replace(uri.AbsolutePath, "/")

    let private urlMatches (pattern: string) (url: string) =
        let scheme, rest =
            if pattern.StartsWith("https://", StringComparison.OrdinalIgnoreCase) then
                "https", pattern.Substring 8
            elif pattern.StartsWith("http://", StringComparison.OrdinalIgnoreCase) then
                "http", pattern.Substring 7
            else
                "", pattern

        let slash = rest.IndexOf '/'
        let authority = if slash < 0 then rest else rest.Substring(0, slash)

        let hasWildcard =
            authority = "*" || authority.StartsWith("*:", StringComparison.Ordinal)

        let subdomain = authority.StartsWith("*.", StringComparison.Ordinal)

        let authorityPattern =
            if hasWildcard then
                "example.invalid" + authority.Substring 1
            elif subdomain then
                authority.Substring 2
            else
                authority

        match tryHttpUri url with
        | Some uri when
            (scheme = "" || scheme = uri.Scheme)
            && authorityPattern <> ""
            && not (
                authorityPattern.Contains '*'
                || authorityPattern.IndexOfAny([| '?'; '#'; '%' |]) >= 0
            )
            && not (authorityPattern.EndsWith ':')
            ->
            match tryHttpUri (uri.Scheme + "://" + authorityPattern) with
            | Some parsed ->
                let host = urlHost uri
                let expected = urlHost parsed

                let hostMatches =
                    hasWildcard
                    || (if subdomain then
                            host.EndsWith("." + expected, StringComparison.Ordinal)
                        else
                            host = expected)

                hostMatches
                && uri.Port = parsed.Port
                && (slash < 0
                    || glob false (repeatedSlashes.Replace(rest.Substring slash, "/")) (urlPath uri))
            | None -> false
        | _ -> false

    let private normalize (path: string) = path.TrimEnd('/')

    let private resolvePattern (scope: Scope) (pattern: string) =
        if pattern.StartsWith("//", StringComparison.Ordinal) then
            Some(pattern.Substring 1)
        elif pattern.StartsWith("~/", StringComparison.Ordinal) then
            Some(normalize scope.home + pattern.Substring 1)
        else
            let relative =
                if pattern.StartsWith("./", StringComparison.Ordinal) then
                    pattern.Substring 2
                else
                    pattern

            scope.directory
            |> Option.map (fun directory -> normalize directory + "/" + relative)

    type private CommandQuote =
        | Unquoted
        | SingleQuoted
        | DoubleQuoted
        | AnsiQuoted

    let private identifierCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_".AsSpan())

    let private isAssignment (word: string) =
        let equals = word.IndexOf '='

        if equals <= 0 then
            false
        else
            let length = if word[equals - 1] = '+' then equals - 1 else equals

            length > 0
            && (Char.IsAsciiLetter word[0] || word[0] = '_')
            && not (word.AsSpan(1, length - 1).ContainsAnyExcept identifierCharacters)

    let private compoundWords =
        [
            "!"
            "if"
            "then"
            "elif"
            "else"
            "for"
            "select"
            "while"
            "until"
            "do"
            "case"
            "time"
            "function"
            "coproc"
        ]
        |> fun words -> words.ToFrozenSet(StringComparer.Ordinal)

    let private shellParts (command: string) =
        let parts = ResizeArray<string>()
        let restricted = ResizeArray<string>()
        let current = Text.StringBuilder()
        let rawWord = Text.StringBuilder()
        let word = Text.StringBuilder()
        let words = ResizeArray<string>()
        let mutable quote = Unquoted
        let mutable redirectOperand = false
        let mutable eligible = true
        let mutable opaque = false
        let mutable i = 0

        let appendRawChar (c: char) =
            current.Append c |> ignore
            rawWord.Append c |> ignore

        let markOpaque () =
            eligible <- false
            opaque <- true

        let clearWord () =
            rawWord.Clear() |> ignore
            word.Clear() |> ignore

        let finishWord () =
            if rawWord.Length > 0 then
                let raw = rawWord.ToString()

                if redirectOperand then
                    redirectOperand <- false
                elif words.Count = 0 && isAssignment raw then
                    ()
                else
                    if words.Count = 0 && (compoundWords.Contains raw || raw.Contains '=') then
                        opaque <- true

                    words.Add(word.ToString())

                clearWord ()

        let flush () =
            finishWord ()
            let part = current.ToString().Trim()

            if part <> "" then
                parts.Add part
                restricted.Add(String.concat " " words)

            current.Clear() |> ignore
            words.Clear()
            redirectOperand <- false

        let charAt index =
            if index < command.Length then command[index] else '\000'

        let skipContinuation index =
            let mutable next = index

            while charAt next = '\\' && charAt (next + 1) = '\n' do
                next <- next + 2

            next

        let descriptorAt index =
            let mutable operand = skipContinuation index

            while charAt operand = ' ' || charAt operand = '\t' do
                operand <- skipContinuation (operand + 1)

            let start = operand

            while Char.IsAsciiDigit(charAt operand) do
                operand <- skipContinuation (operand + 1)

            operand > start
            && (operand = command.Length || " \t\n;&|<>()".Contains(charAt operand))

        let redirect (syntax: string) =
            if
                not redirectOperand
                && rawWord.Length > 0
                && Seq.forall Char.IsAsciiDigit (rawWord.ToString())
            then
                clearWord ()

            finishWord ()
            current.Append syntax |> ignore
            redirectOperand <- true

        while i < command.Length do
            let c = command[i]
            let immediate = charAt (i + 1)

            let following =
                if quote = Unquoted && "$&|<>".Contains c then
                    skipContinuation (i + 1)
                else
                    i + 1

            let next = charAt following

            let literal () =
                appendRawChar c
                word.Append c |> ignore

            match quote, c with
            | (SingleQuoted | AnsiQuoted), '\''
            | DoubleQuoted, '"' ->
                appendRawChar c
                quote <- Unquoted
            | Unquoted, ('\'' | '"') ->
                appendRawChar c
                quote <- if c = '\'' then SingleQuoted else DoubleQuoted
            | (SingleQuoted | DoubleQuoted | AnsiQuoted), ('\n' | '\r') ->
                eligible <- false
                literal ()
            | SingleQuoted, _ -> literal ()
            | _, '\\' when i + 1 = command.Length ->
                markOpaque ()
                literal ()
            | _, '\\' when immediate = '\n' && quote <> AnsiQuoted -> i <- i + 1
            | _, '\\' when quote <> DoubleQuoted || "\"\\$`".Contains immediate ->
                current.Append(command, i, 2) |> ignore
                rawWord.Append(command, i, 2) |> ignore
                word.Append immediate |> ignore
                i <- i + 1
            | AnsiQuoted, _ -> literal ()
            | Unquoted, '$' when next = '\'' ->
                markOpaque ()
                current.Append "$'" |> ignore
                rawWord.Append "$'" |> ignore
                quote <- AnsiQuoted
                i <- following
            | _, ('$' | '`') ->
                markOpaque ()
                literal ()
            | Unquoted, '#' when rawWord.Length = 0 ->
                let newline = command.IndexOf('\n', i)
                let stop = if newline < 0 then command.Length else newline
                current.Append(command, i, stop - i) |> ignore
                i <- stop - 1
            | Unquoted, (' ' | '\t') ->
                finishWord ()
                current.Append c |> ignore
            | Unquoted, ('&' | '|') when c = next ->
                flush ()
                i <- following
            | Unquoted, ('<' | '>') when next = '&' ->
                eligible <- eligible && descriptorAt (following + 1)
                redirect (if c = '<' then "<&" else ">&")
                i <- following
            | Unquoted, '&' when next = '>' ->
                eligible <- false
                let third = skipContinuation (following + 1)
                let append = charAt third = '>'
                redirect (if append then "&>>" else "&>")
                i <- if append then third else following
            | Unquoted, ('&' | '|' | ';' | '\n') -> flush ()
            | Unquoted, '<' when next = '<' ->
                eligible <- false
                let third = skipContinuation (following + 1)

                if charAt third = '<' then
                    redirect "<<<"
                    i <- third
                else
                    markOpaque ()
                    redirect "<<"
                    i <- following
            | Unquoted, ('<' | '>') ->
                eligible <- false

                if next = '(' then
                    markOpaque ()

                if (c = '>' && (next = '|' || next = '>')) || (c = '<' && next = '>') then
                    redirect (c.ToString() + next.ToString())
                    i <- following
                else
                    redirect (c.ToString())
            | Unquoted, ('(' | ')' | '{' | '}') ->
                markOpaque ()
                literal ()
            | _ -> literal ()

            i <- i + 1

        flush ()

        let opaque = opaque || quote <> Unquoted
        List.ofSeq parts, eligible && not opaque, opaque, List.ofSeq restricted

    /// Splits a command at operators outside quotes and redirections.
    let internal commandParts (command: string) =
        let parts, _, _, _ = shellParts command
        parts

    let private toolMatches (rule: Rule) (subject: Subject) =
        String.Equals(rule.tool, subject.tool, StringComparison.Ordinal)

    /// Whether a path lies within a directory, after normalization.
    let within directory path = Galatea.HostPaths.within directory path

    let internal requiresReadApproval
        (deniedPaths: string list)
        (sessionDirectory: string)
        (projectMemory: string option)
        (path: string)
        : bool =
        let path = Path.GetFullPath path

        deniedPaths
        |> List.exists (fun denied ->
            // An owned directory can reopen a subtree of a denied ancestor, never a denied entry inside it.
            let owns directory =
                within directory path
                && within denied directory
                && not (within directory denied)

            (ExtraDir.containsPath denied path || Galatea.HostPaths.protects denied path)
            && not (owns sessionDirectory || Option.exists owns projectMemory))

    let private matches restrictive (scope: Scope) opaque parts (subject: Subject) (rule: Rule) =
        toolMatches rule subject
        && match rule.pattern, subject.target with
           | None, _ -> true
           | Some pattern, Target.Path path ->
               resolvePattern scope pattern
               |> Option.exists (fun pattern ->
                   let name = normalize (Path.GetFullPath path)

                   glob true pattern name
                   || (restrictive
                       && OperatingSystem.IsMacOS()
                       && glob true (pattern.ToUpperInvariant()) (name.ToUpperInvariant())))
           // An unresolved command could contain a match, even in Bypass or Auto.
           | Some pattern, Target.Command _ -> opaque || List.exists (glob false pattern) parts
           | Some pattern, Target.Url url -> urlMatches pattern url
           | Some _, Target.Nothing -> false

    let private under (subject: Subject) contains directory =
        match subject.target with
        | Target.Path path -> contains directory path
        | Target.Command _
        | Target.Url _
        | Target.Nothing -> false

    let private modeDefault (mode: PermissionMode) (scope: Scope) (subject: Subject) =
        let under = under subject

        let readable =
            (Option.exists (under within) scope.directory)
            || under within scope.sessionDirectory
            || Option.exists (under within) scope.projectMemory
            || List.exists (under within) scope.readablePaths
            || List.exists (fun (extra: ExtraDir) -> under within extra.path) scope.extraDirs

        let editable =
            ((Option.exists (under within) scope.directory)
             || List.exists
                 (fun (extra: ExtraDir) -> extra.access = WorkspaceAccess.ReadWrite && under within extra.path)
                 scope.extraDirs)
            && not (List.exists (under Galatea.HostPaths.protects) scope.protectedPaths)

        match mode, subject.kind with
        | _, ToolKind.Harness
        | _, ToolKind.Agent -> Decision.Allow
        | _, ToolKind.Read when readable -> Decision.Allow
        | _, ToolKind.Edit when editable -> Decision.Allow
        | _, ToolKind.Shell when
            (match subject.target with
             | Target.Command(CommandScope.OfflineSandbox, _) -> true
             | _ -> false)
            ->
            Decision.Allow
        | PermissionMode.Bypass, _ -> Decision.Allow
        | PermissionMode.Auto, _ -> Decision.Classify
        | _ -> Decision.Ask

    /// Allow rules that cover exactly this call, for an "always allow" answer: the absolute path, each part of a
    /// compound command, the URL scheme and authority, or the whole tool when the call names no target. None when a target contains `*`, which a
    /// pattern would read as a wildcard, or when a path has no `//` form on this platform.
    let suggest (subject: Subject) =
        let rule pattern =
            {
                tool = subject.tool
                pattern = pattern
            }

        match subject.target with
        | Target.Nothing -> Some [ rule None ]
        | Target.Url url ->
            tryHttpUri url
            |> Option.map (fun uri ->
                let host = urlHost uri
                let hostPort = if uri.IsDefaultPort then host else $"%s{host}:%d{uri.Port}"
                [ rule (Some $"%s{uri.Scheme}://%s{hostPort}") ])
        | Target.Path path ->
            let full = normalize (Path.GetFullPath path)

            if full.StartsWith("/", StringComparison.Ordinal) && not (full.Contains '*') then
                Some [ rule (Some("/" + full)) ]
            else
                None
        | Target.Command(CommandScope.Unsandboxed, _) -> None
        | Target.Command(_, command) ->
            match shellParts command with
            | parts, true, _, _ when
                not parts.IsEmpty
                && not (List.exists (fun (part: string) -> part.Contains '*') parts)
                ->
                Some(parts |> List.distinct |> List.map (Some >> rule))
            | _ -> None

    let decide (mode: PermissionMode) (rules: Rules) (scope: Scope) (subject: Subject) =
        let parts, permitsAllow, opaque, restricted =
            match subject.target with
            | Target.Command(_, command) -> shellParts command
            | _ -> [], true, false, []

        let any restrictive list =
            list
            |> List.exists (matches restrictive scope opaque (parts @ restricted) subject)

        // Each part of a compound command must be covered by some allow rule; other targets need one rule.
        let allowed (list: Rule list) =
            match subject.target with
            | Target.Command(CommandScope.Unsandboxed, _) -> false
            | Target.Command _ ->
                permitsAllow
                && not parts.IsEmpty
                && parts
                   |> List.forall (fun part ->
                       list
                       |> List.exists (fun rule ->
                           toolMatches rule subject
                           && Option.forall (fun p -> glob false p part) rule.pattern))
            | Target.Path _
            | Target.Url _
            | Target.Nothing -> any false list

        match mode, subject.kind, subject.target with
        | _ when any true rules.deny -> Decision.Deny $"A deny rule blocks %s{subject.tool}."
        | PermissionMode.Plan, ToolKind.Edit, _ ->
            Decision.Deny "Plan mode is read-only. Switch out of Plan mode to modify files."
        | PermissionMode.Plan, _, Target.Command((CommandScope.NetworkSandbox | CommandScope.Unsandboxed), _) ->
            Decision.Deny "Plan mode keeps shell commands offline and read-only."
        | PermissionMode.Plan, ToolKind.External, _ -> Decision.Ask
        | _, ToolKind.Edit, Target.Path _ when
            List.exists (under subject ExtraDir.protectsPath) scope.readOnlyExtraPaths
            ->
            Decision.Deny "This extra directory is read-only."
        | PermissionMode.Bypass, _, _ when subject.tool <> BuiltInTool.Todo && subject.tool <> BuiltInTool.ToolSearch ->
            Decision.Allow
        | _, ToolKind.Read, Target.Path path when
            requiresReadApproval scope.deniedPaths scope.sessionDirectory scope.projectMemory path
            ->
            Decision.Ask
        | _ when subject.tool <> BuiltInTool.AskUser && any true rules.ask -> Decision.Ask
        | _ when allowed rules.allow -> Decision.Allow
        | _ -> modeDefault mode scope subject
