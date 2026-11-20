namespace Galatea.Agent

open System
open System.IO

/// What a tool does, as permission modes see it.
[<RequireQualifiedAccess>]
type ToolKind =
    | Read
    | Edit
    | Execute
    /// Commands confined by an operating-system or container sandbox, which bounds their effects.
    | Sandboxed
    | Agent
    /// Harness operations such as asking the user or stopping a task.
    | Harness
    /// Configured external services such as MCP tools.
    | External

/// What a call acts on, extracted by its tool adapter.
[<RequireQualifiedAccess>]
type Target =
    | Path of string
    | Command of string
    | Nothing

type Subject =
    { tool: string
      kind: ToolKind
      target: Target }

/// `Tool` or `Tool(pattern)`. Path patterns use `**` and `*`; `//` is absolute, `~/` is the
/// home directory, and other patterns are relative to the working directory.
/// Command patterns use `*` for any text.
type Rule =
    { tool: string; pattern: string option }

type Rules =
    { deny: Rule list
      ask: Rule list
      allow: Rule list }

/// Where relative paths and `~/` patterns resolve. Reads inside the working directory or the
/// Session's own storage directory (task outputs, saved results) need no prompt.
type Scope =
    { directory: string
      sessionDirectory: string
      home: string }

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
                { tool = text.Substring(0, open')
                  pattern = Some(text.Substring(open' + 1, text.Length - open' - 2)) }

module Permissions =
    let empty = { deny = []; ask = []; allow = [] }

    /// The text form that `Rule.parse` reads.
    let format (rule: Rule) =
        match rule.pattern with
        | None -> rule.tool
        | Some pattern -> $"%s{rule.tool}(%s{pattern})"

    /// Glob matching. With `pathSegments`, `*` stops at `/` and `**` crosses it.
    let glob pathSegments (pattern: string) (text: string) =
        let rec go p t =
            if p = pattern.Length then
                t = text.Length
            elif pattern[p] = '*' then
                let crosses = p + 1 < pattern.Length && pattern[p + 1] = '*'
                let next = if crosses then p + 2 else p + 1

                let rec tryFrom i =
                    if go next i then true
                    elif i = text.Length then false
                    elif pathSegments && not crosses && text[i] = '/' then false
                    else tryFrom (i + 1)

                tryFrom t
            else
                t < text.Length && pattern[p] = text[t] && go (p + 1) (t + 1)

        go 0 0

    let private normalize (path: string) = path.Replace('\\', '/').TrimEnd('/')

    let private resolvePattern (scope: Scope) (pattern: string) =
        if pattern.StartsWith("//", StringComparison.Ordinal) then
            pattern.Substring 1
        elif pattern.StartsWith("~/", StringComparison.Ordinal) then
            normalize scope.home + pattern.Substring 1
        else
            let relative =
                if pattern.StartsWith("./", StringComparison.Ordinal) then
                    pattern.Substring 2
                else
                    pattern

            normalize scope.directory + "/" + relative

    /// Splits a command at `&&`, `||`, `;`, `|`, and newlines outside quotes.
    let commandParts (command: string) =
        let parts = ResizeArray<string>()
        let current = Text.StringBuilder()
        let mutable quote = None
        let mutable i = 0

        let flush () =
            let part = current.ToString().Trim()

            if part <> "" then
                parts.Add part

            current.Clear() |> ignore

        while i < command.Length do
            let c = command[i]

            match quote with
            | Some q ->
                current.Append c |> ignore

                if c = q then
                    quote <- None
            | None when c = '\'' || c = '"' ->
                quote <- Some c
                current.Append c |> ignore
            | None when c = ';' || c = '\n' -> flush ()
            | None when (c = '&' || c = '|') && i + 1 < command.Length && command[i + 1] = c ->
                flush ()
                i <- i + 1
            | None when c = '|' -> flush ()
            | None -> current.Append c |> ignore

            i <- i + 1

        flush ()
        List.ofSeq parts

    let private toolMatches (rule: Rule) (subject: Subject) =
        String.Equals(rule.tool, subject.tool, StringComparison.Ordinal)

    /// Whether a path lies within a directory, after normalization.
    let within (directory: string) (path: string) =
        let directory = normalize (Path.GetFullPath directory)
        let path = normalize (Path.GetFullPath path)
        path = directory || path.StartsWith(directory + "/", StringComparison.Ordinal)

    /// A rule matches when its tool matches and its pattern, if any, matches the target.
    /// For commands, `all` requires every part of the given command to match; otherwise any part (deny, ask).
    let private matches (scope: Scope) all (subject: Subject) (rule: Rule) =
        toolMatches rule subject
        && match rule.pattern, subject.target with
           | None, _ -> true
           | Some pattern, Target.Path path ->
               glob true (resolvePattern scope pattern) (normalize (Path.GetFullPath path))
           | Some pattern, Target.Command command ->
               let parts = commandParts command
               let test part = glob false pattern part

               not parts.IsEmpty
               && (if all then
                       List.forall test parts
                   else
                       List.exists test parts)
           | Some _, Target.Nothing -> false

    let private modeDefault (mode: PermissionMode) (scope: Scope) (subject: Subject) =
        let under directory =
            match subject.target with
            | Target.Path path -> within directory path
            | Target.Command _
            | Target.Nothing -> false

        // Reads cover the working directory and the Session's own files; edits only the working directory.
        let readable = under scope.directory || under scope.sessionDirectory
        let editable = under scope.directory

        match mode, subject.kind with
        | _, ToolKind.Harness
        | _, ToolKind.Agent -> Decision.Allow
        | _, ToolKind.Read when readable -> Decision.Allow
        | PermissionMode.AcceptEdits, ToolKind.Edit when editable -> Decision.Allow
        // The sandbox enforces the boundary, so confined commands run without a prompt (deny and ask rules still apply).
        | (PermissionMode.Default | PermissionMode.AcceptEdits | PermissionMode.Auto), ToolKind.Sandboxed ->
            Decision.Allow
        | PermissionMode.Bypass, _ -> Decision.Allow
        | PermissionMode.Auto, _ -> Decision.Classify
        | _ -> Decision.Ask

    /// Allow rules that cover exactly this call, for an "always allow" answer: the absolute path, each part of a
    /// compound command, or the whole tool when the call names no target. None when a target contains `*`, which a
    /// pattern would read as a wildcard, or when a path has no `//` form on this platform.
    let suggest (subject: Subject) =
        let rule pattern =
            { tool = subject.tool
              pattern = pattern }

        match subject.target with
        | Target.Nothing -> Some [ rule None ]
        | Target.Path path ->
            let full = normalize (Path.GetFullPath path)

            if full.StartsWith("/", StringComparison.Ordinal) && not (full.Contains '*') then
                Some [ rule (Some("/" + full)) ]
            else
                None
        | Target.Command command ->
            match commandParts command with
            | [] -> None
            | parts when parts |> List.exists (fun part -> part.Contains '*') -> None
            | parts -> Some(parts |> List.distinct |> List.map (Some >> rule))

    /// Deny rules, then the Plan restriction, then ask rules, then allow rules, then the mode default.
    /// Deny applies in every mode; Plan never permits edits or commands.
    let decide (mode: PermissionMode) (rules: Rules) (scope: Scope) (subject: Subject) =
        let any all list =
            list |> List.exists (matches scope all subject)

        // Each part of a compound command must be covered by some allow rule; other targets need one rule.
        let allowed (list: Rule list) =
            match subject.target with
            | Target.Command command ->
                let parts = commandParts command

                not parts.IsEmpty
                && parts
                   |> List.forall (fun part ->
                       list
                       |> List.exists (
                           matches
                               scope
                               true
                               { subject with
                                   target = Target.Command part }
                       ))
            | Target.Path _
            | Target.Nothing -> any true list

        if any false rules.deny then
            Decision.Deny $"A deny rule blocks %s{subject.tool}."
        elif
            mode = PermissionMode.Plan
            && (subject.kind = ToolKind.Edit
                || subject.kind = ToolKind.Execute
                || subject.kind = ToolKind.Sandboxed)
        then
            Decision.Deny "Plan mode does not permit edits or commands."
        elif any false rules.ask then
            Decision.Ask
        elif allowed rules.allow then
            Decision.Allow
        else
            modeDefault mode scope subject
