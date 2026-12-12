namespace Galatea.Agent

open Galatea.Core
open System
open System.IO

[<RequireQualifiedAccess>]
type CommandScope =
    | OfflineSandbox
    | NetworkSandbox
    | Unsandboxed

    member this.key =
        match this with
        | CommandScope.OfflineSandbox -> "offline"
        | CommandScope.NetworkSandbox -> "network"
        | CommandScope.Unsandboxed -> "unsandboxed"

/// What a call acts on, extracted by its tool adapter.
[<RequireQualifiedAccess>]
type Target =
    | Path of string
    | Scope of CommandScope
    | Url of string
    | Nothing

type Subject =
    {
        tool: string
        effect: ToolEffect
        target: Target
    }

/// `Tool` or `Tool(pattern)`. Path patterns use `**` and `*`; `//` is absolute, `~/` is the
/// home directory, and other patterns are relative to the working directory.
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
    /// `Auto` escalation: no rule decides, so a classifier request decides.
    | Classify

module Rule =
    let private shellScopes =
        [
            CommandScope.OfflineSandbox
            CommandScope.NetworkSandbox
            CommandScope.Unsandboxed
        ]
        |> List.map _.key

    let parse (text: string) : Result<Rule, string> =
        let text = text.Trim()
        let i = text.IndexOf '('
        let tool = if i < 0 then text else text.Substring(0, i).TrimEnd()

        if tool = "" || tool.Contains ')' || Seq.exists Char.IsWhiteSpace tool then
            Error "A permission rule needs a tool name."
        elif i < 0 then
            Ok { tool = tool; pattern = None }
        else
            let pattern =
                if text.EndsWith ')' && i < text.Length - 2 then
                    text.Substring(i + 1, text.Length - i - 2)
                else
                    ""

            if tool = "shell" && not (List.contains pattern shellScopes) then
                Error
                    "Use shell(offline), shell(network), or shell(unsandboxed). For commands use permissions.classifier_allow or permissions.classifier_block."
            elif pattern = "" then
                Error $"Permission rule '{text}' must be Tool or Tool(pattern)."
            else
                Ok { tool = tool; pattern = Some pattern }

module Permissions =
    let empty = { deny = []; ask = []; allow = [] }

    /// Saving "Always allow" can extend the allow list while the reviewed call is waiting.
    let preservesReview (previous: Rules) (current: Rules) =
        previous.deny = current.deny
        && previous.ask = current.ask
        && (previous.allow = current.allow
            || Set.isSubset (Set.ofList previous.allow) (Set.ofList current.allow))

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

    let private matches restrictive (scope: Scope) (subject: Subject) (rule: Rule) =
        let toolMatches =
            rule.tool = subject.tool
            || (rule.tool.StartsWith("mcp__", StringComparison.Ordinal)
                && glob false rule.tool subject.tool)

        toolMatches
        && match subject.target, rule.pattern with
           | Target.Scope command, pattern ->
               if restrictive then
                   Option.forall ((=) command.key) pattern
               else
                   command = CommandScope.OfflineSandbox && pattern.IsNone
           | _, None -> true
           | Target.Path path, Some pattern ->
               resolvePattern scope pattern
               |> Option.exists (fun pattern ->
                   let name = normalize (Path.GetFullPath path)

                   glob true pattern name
                   || (restrictive
                       && OperatingSystem.IsMacOS()
                       && glob true (pattern.ToUpperInvariant()) (name.ToUpperInvariant())))
           | Target.Url url, Some pattern -> HttpTarget.matches (glob false) pattern url
           | Target.Nothing, Some _ -> false

    /// Shell approvals always apply to one call.
    let suggest (subject: Subject) =
        let tool = subject.tool
        let rule pattern = { tool = tool; pattern = pattern }

        match subject.target with
        | Target.Nothing -> Some [ rule None ]
        | Target.Url url ->
            HttpTarget.tryParse url
            |> Option.map (fun uri ->
                let host = HttpTarget.hostName uri
                let hostPort = if uri.IsDefaultPort then host else $"%s{host}:%d{uri.Port}"
                [ rule (Some $"%s{uri.Scheme}://%s{hostPort}") ])
        | Target.Path path ->
            let full = normalize (Path.GetFullPath path)

            if full.StartsWith("/", StringComparison.Ordinal) && not (full.Contains '*') then
                Some [ rule (Some("/" + full)) ]
            else
                None
        | Target.Scope _ -> None

    let decide
        (mode: PermissionMode)
        (escalation: EscalationPolicy)
        (rules: Rules)
        (scope: Scope)
        (subject: Subject)
        : Decision =
        let any restrictive =
            List.exists (matches restrictive scope subject)

        let denied = Decision.Deny $"Escalation policy denies {subject.tool}."

        let ask, outside =
            match escalation with
            | EscalationPolicy.Auto -> Decision.Ask, Decision.Classify
            | EscalationPolicy.Ask -> Decision.Ask, Decision.Ask
            | EscalationPolicy.Deny -> denied, denied

        let under path root = within root path

        let workspace path =
            Option.exists (under path) scope.directory

        let readable path =
            workspace path
            || within scope.sessionDirectory path
            || Option.exists (under path) scope.projectMemory
            || List.exists (under path) scope.readablePaths
            || List.exists (fun (extra: ExtraDir) -> within extra.path path) scope.extraDirs

        let editable path =
            (workspace path
             || List.exists
                 (fun (extra: ExtraDir) -> extra.access = WorkspaceAccess.ReadWrite && within extra.path path)
                 scope.extraDirs)
            && not (List.exists (fun root -> Galatea.HostPaths.protects root path) scope.protectedPaths)

        match mode, subject.effect, subject.target with
        | _ when any true rules.deny -> Decision.Deny $"A deny rule blocks {subject.tool}."
        | PermissionMode.Plan, _, Target.Scope(CommandScope.NetworkSandbox | CommandScope.Unsandboxed) ->
            Decision.Deny "Plan mode keeps shell commands offline and read-only."
        | PermissionMode.Plan, ToolEffect.IsolatedWrite, _ ->
            Decision.Deny "Plan mode is read-only. Switch out of Plan mode to modify files."
        | PermissionMode.Plan, ToolEffect.HostOrExternal, _ -> ask
        | _, ToolEffect.IsolatedWrite, Target.Path path when
            List.exists (fun root -> ExtraDir.protectsPath root path) scope.readOnlyExtraPaths
            ->
            Decision.Deny "This extra directory is read-only."
        | _ when subject.tool = BuiltInTool.AskUser && escalation = EscalationPolicy.Deny -> denied
        | PermissionMode.Bypass, _, _ when
            (subject.tool = BuiltInTool.Todo || subject.tool = BuiltInTool.ToolSearch)
            && any true rules.ask
            ->
            ask
        | PermissionMode.Bypass, _, _ -> Decision.Allow
        | _, ToolEffect.ReadOnly, Target.Path path when
            requiresReadApproval scope.deniedPaths scope.sessionDirectory scope.projectMemory path
            ->
            ask
        | _ when subject.tool <> BuiltInTool.AskUser && any true rules.ask -> ask
        | _ when any false rules.allow -> Decision.Allow
        | _, ToolEffect.ReadOnly, Target.Nothing -> Decision.Allow
        | _, ToolEffect.ReadOnly, Target.Path path when readable path -> Decision.Allow
        | _, ToolEffect.IsolatedWrite, Target.Path path when editable path -> Decision.Allow
        | _, _, Target.Scope CommandScope.OfflineSandbox -> Decision.Allow
        | (PermissionMode.Plan | PermissionMode.Default),
          (ToolEffect.ReadOnly | ToolEffect.IsolatedWrite | ToolEffect.ControlledNetwork | ToolEffect.HostOrExternal),
          _ -> outside
