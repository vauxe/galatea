module Galatea.Agent.PermissionsTests

open Galatea.Core
open System
open System.IO
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Agent

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(300).WithEndSize(30).WithQuietOnSuccess(true)

let private directory =
    {
        directory = Some "/work"
        sessionDirectory = "/data/sessions/s"
        projectMemory = None
        readablePaths = []
        deniedPaths = []
        extraDirs = []
        readOnlyExtraPaths = []
        worktreeRoot = None
        protectedPaths = [ "/work/.git/hooks"; "/work/state" ]
        home = "/home/user"
    }

let private rule text =
    match Rule.parse text with
    | Ok rule -> rule
    | Error message -> failtest message

let private subject tool kind target =
    {
        tool = tool
        effect = kind
        target = target
    }

let private shell scope =
    subject "shell" ToolEffect.IsolatedWrite (Target.Scope scope)

let private edit path =
    subject "edit" ToolEffect.IsolatedWrite (Target.Path path)

let private read path =
    subject "read" ToolEffect.ReadOnly (Target.Path path)

let private modes = [ PermissionMode.Default; PermissionMode.Bypass ]

let private kinds =
    [
        ToolEffect.ReadOnly
        ToolEffect.ControlledNetwork
        ToolEffect.IsolatedWrite
        ToolEffect.HostOrExternal
    ]

let private targets =
    [
        Target.Path "/work/src/a.fs"
        Target.Path "/etc/passwd"
        Target.Scope CommandScope.OfflineSandbox
        Target.Scope CommandScope.NetworkSandbox
        Target.Scope CommandScope.Unsandboxed
        Target.Nothing
    ]

let private tools = [ "read"; "edit"; "shell"; "mcp__x__y" ]

let private patterns =
    [ None; Some "**"; Some "src/**"; Some "//etc/*"; Some "npm *"; Some "rm *" ]

let private arbitraryRule =
    Gen.map2 (fun tool pattern -> { tool = tool; pattern = pattern }) (Gen.elements tools) (Gen.elements patterns)

let private arbitraryCase =
    gen {
        let! mode = Gen.elements modes
        let! kind = Gen.elements kinds
        let! target = Gen.elements targets
        let! tool = Gen.elements tools
        let! deny = Gen.listOfLength 2 arbitraryRule
        let! ask = Gen.listOfLength 2 arbitraryRule
        let! allow = Gen.listOfLength 3 arbitraryRule

        return
            mode,
            {
                deny = deny
                ask = ask
                allow = allow
            },
            subject tool kind target
    }
    |> Arb.fromGen

let private globReference pathSegments (pattern: string) (text: string) =
    let rec matches patternIndex textIndex =
        match patternIndex with
        | i when i = pattern.Length -> textIndex = text.Length
        | i when pattern[i] = '*' ->
            let doubleStar = i + 1 < pattern.Length && pattern[i + 1] = '*'
            let next = i + (if doubleStar then 2 else 1)
            let available = text.Substring textIndex
            let slash = available.IndexOf '/'

            let limit =
                if pathSegments && not doubleStar && slash >= 0 then
                    slash
                else
                    available.Length

            seq { 0..limit } |> Seq.exists (fun length -> matches next (textIndex + length))
        | i ->
            textIndex < text.Length
            && pattern[i] = text[textIndex]
            && matches (i + 1) (textIndex + 1)

    matches 0 0

let tests =
    testList
        "permissions"
        [
            testList
                "filesystem/integration"
                [
                    testCase "credential aliases inside owned storage still require explicit approval"
                    <| fun () ->
                        let temp = Directory.CreateTempSubdirectory()

                        try
                            let data = Path.Combine(temp.FullName, "data")
                            let session = Path.Combine(data, "sessions", "own")
                            let privateFiles = Directory.CreateDirectory(Path.Combine(session, "credentials"))
                            let ssh = Path.Combine(temp.FullName, ".ssh")
                            Directory.CreateSymbolicLink(ssh, privateFiles.FullName) |> ignore
                            let alias = Path.Combine(temp.FullName, "alias")
                            Directory.CreateSymbolicLink(alias, ssh) |> ignore

                            let scope =
                                { directory with
                                    directory = Some temp.FullName
                                    sessionDirectory = session
                                    deniedPaths = [ data; ssh ]
                                }

                            let decide path =
                                Permissions.decide
                                    PermissionMode.Default
                                    EscalationPolicy.Auto
                                    Permissions.empty
                                    scope
                                    (read path)

                            for root in [ ssh; privateFiles.FullName; alias ] do
                                Expect.equal (decide (Path.Combine(root, "identity"))) Decision.Ask root

                            Expect.equal (decide (Path.Combine(session, "files", "result"))) Decision.Allow "own result"
                        finally
                            temp.Delete true

                    testCase "an absent Git hooks directory protects case variants before creation"
                    <| fun () ->
                        let temp = Directory.CreateTempSubdirectory()

                        try
                            let git = Directory.CreateDirectory(Path.Combine(temp.FullName, ".git"))

                            let scope =
                                { directory with
                                    directory = Some temp.FullName
                                    protectedPaths = [ Path.Combine(git.FullName, "hooks") ]
                                }

                            let candidate = Path.Combine(git.FullName, "HOOKS", "pre-commit")

                            Expect.equal
                                (Permissions.decide
                                    PermissionMode.Default
                                    EscalationPolicy.Ask
                                    Permissions.empty
                                    scope
                                    (edit candidate))
                                Decision.Ask
                                "a new spelling cannot inherit the workspace edit grant"
                        finally
                            temp.Delete true

                    testCase "an existing protected root rejects a missing case variant"
                    <| fun () ->
                        let temp = Directory.CreateTempSubdirectory()

                        try
                            let hooks = Directory.CreateDirectory(Path.Combine(temp.FullName, ".git", "hooks"))
                            let variant = Path.Combine(temp.FullName, ".git", "HOOKS")
                            let candidate = Path.Combine(variant, "pre-commit")

                            let scope =
                                { directory with
                                    directory = Some temp.FullName
                                    protectedPaths = [ hooks.FullName ]
                                }

                            Expect.equal
                                (Permissions.decide
                                    PermissionMode.Default
                                    EscalationPolicy.Ask
                                    Permissions.empty
                                    scope
                                    (edit candidate))
                                Decision.Ask
                                "the protected subtree includes its uncreated spelling"

                            Expect.equal
                                (Permissions.within hooks.FullName candidate)
                                (Directory.Exists variant)
                                "a workspace grant still requires directory identity"
                        finally
                            temp.Delete true

                    testCase "workspace grants follow directory identity for existing and new descendants"
                    <| fun () ->
                        let temp = Directory.CreateTempSubdirectory()

                        try
                            let root = Path.Combine(temp.FullName, "Work")
                            let sibling = Path.Combine(temp.FullName, "work")
                            Directory.CreateDirectory root |> ignore
                            let aliases = Directory.Exists sibling
                            Directory.CreateDirectory sibling |> ignore

                            let scope =
                                { directory with
                                    directory = Some root
                                    protectedPaths = []
                                }

                            let target dir = Path.Combine(dir, "new", "file")

                            let decide dir =
                                Permissions.decide
                                    PermissionMode.Default
                                    EscalationPolicy.Ask
                                    Permissions.empty
                                    scope
                                    (edit (target dir))

                            Expect.equal (decide root) Decision.Allow "new descendant of existing root"

                            Expect.equal
                                (decide sibling)
                                (if aliases then Decision.Allow else Decision.Ask)
                                "actual volume policy"

                            let outside = Path.Combine(temp.FullName, "external")
                            Directory.CreateDirectory outside |> ignore
                            let link = Path.Combine(root, "link")
                            Directory.CreateSymbolicLink(link, outside) |> ignore
                            Expect.equal (decide link) Decision.Ask "symlink ancestor escapes the grant"

                            let protectedScope =
                                { scope with
                                    directory = Some temp.FullName
                                    protectedPaths = [ root ]
                                }

                            Expect.equal
                                (Permissions.decide
                                    PermissionMode.Default
                                    EscalationPolicy.Ask
                                    Permissions.empty
                                    protectedScope
                                    (edit (target sibling)))
                                (if aliases then Decision.Ask else Decision.Allow)
                                "protected directory identity"
                        finally
                            temp.Delete true

                    testCase "a read-only extra attenuates nested grants at case aliases"
                    <| fun () ->
                        let temp = Directory.CreateTempSubdirectory()

                        try
                            let reference = Directory.CreateDirectory(Path.Combine(temp.FullName, "Reference"))
                            let variant = Path.Combine(temp.FullName, "reference")
                            let aliases = Directory.Exists variant
                            let nested = Path.Combine(variant, "nested")

                            let settings =
                                { ModelFixture.settings "model" [] PermissionMode.Default with
                                    workspace = Workspace.Dir(temp.FullName, WorkspaceAccess.ReadWrite)
                                    extraDirs =
                                        [
                                            {
                                                path = reference.FullName
                                                access = WorkspaceAccess.ReadOnly
                                            }
                                            {
                                                path = nested
                                                access = WorkspaceAccess.ReadWrite
                                            }
                                        ]
                                }

                            let check access message =
                                Expect.equal
                                    (settings.effectiveExtraDirs |> List.map _.access)
                                    [ WorkspaceAccess.ReadOnly; access ]
                                    message

                            check WorkspaceAccess.ReadOnly "an unproven alias cannot inherit write access"

                            Directory.CreateDirectory nested |> ignore

                            check
                                (if aliases then
                                     WorkspaceAccess.ReadOnly
                                 else
                                     WorkspaceAccess.ReadWrite)
                                "effective access follows the volume's case identity"
                        finally
                            temp.Delete true

                    testCase "a nonresolving read-only extra protects its bound subtree"
                    <| fun () ->
                        let temp = Directory.CreateTempSubdirectory()

                        try
                            let bound = Path.Combine(temp.FullName, "reference")
                            Directory.CreateSymbolicLink(bound, bound) |> ignore

                            let scope =
                                { directory with
                                    directory = Some temp.FullName
                                    readOnlyExtraPaths = [ bound ]
                                }

                            let decide path =
                                Permissions.decide
                                    PermissionMode.Default
                                    EscalationPolicy.Ask
                                    Permissions.empty
                                    scope
                                    (edit path)

                            Expect.equal
                                (decide (Path.Combine(bound, "file")))
                                (Decision.Deny "This extra directory is read-only.")
                                "the bound path is protected even when it cannot resolve"

                            Expect.equal
                                (decide (Path.Combine(temp.FullName, "file")))
                                Decision.Allow
                                "an unrelated path remains editable"
                        finally
                            temp.Delete true
                ]
            testList
                "unit"
                [
                    testCase "protected reads require approval outside Bypass and deny rules always win"
                    <| fun () ->
                        let scope =
                            { directory with
                                directory = Some directory.home
                                deniedPaths = [ "/data"; "/home/user/.ssh"; "/home/user/.netrc" ]
                                readablePaths = [ "/data" ]
                                projectMemory = Some "/data/memory/project"
                            }

                        let allow =
                            { Permissions.empty with
                                allow = [ rule "read" ]
                            }

                        let ask = { allow with ask = [ rule "read" ] }
                        let deny = { ask with deny = [ rule "read" ] }

                        for mode in PermissionMode.Plan :: modes do
                            let decide rules path =
                                Permissions.decide mode EscalationPolicy.Ask rules scope (read path)

                            let expected =
                                if mode = PermissionMode.Bypass then
                                    Decision.Allow
                                else
                                    Decision.Ask

                            for path in
                                [
                                    "/home/user/.ssh/key"
                                    "/home/user/.netrc"
                                    "/data"
                                    "/data/sessions/sibling/files/input"
                                    "/data/memory/project-other/MEMORY.md"
                                ] do
                                Expect.equal (decide Permissions.empty path) expected $"%O{mode} %s{path}"
                                Expect.equal (decide allow path) expected "allow cannot override protected reads"
                                Expect.equal (decide ask path) expected "Bypass precedes ask"
                                Expect.equal (decide deny path) (Decision.Deny "A deny rule blocks read.") "deny wins"

                            for path in
                                [
                                    "/data/sessions/s/files/out"
                                    "/data/memory/project/MEMORY.md"
                                    "/home/user/.ssh-old"
                                ] do
                                Expect.equal (decide Permissions.empty path) Decision.Allow path

                        let memory = read "/data/memory/project/MEMORY.md"
                        let outside = { scope with readablePaths = [] }

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Auto
                                Permissions.empty
                                outside
                                memory)
                            Decision.Allow
                            "project memory is an explicit read grant"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Auto
                                Permissions.empty
                                { scope with projectMemory = None }
                                memory)
                            Decision.Ask
                            "a broad readable path never grants project memory"

                    testCase "extra directories scope reads and writes while preserving explicit rules"
                    <| fun () ->
                        let extraDirs =
                            [
                                {
                                    path = "/work/readonly"
                                    access = WorkspaceAccess.ReadOnly
                                }
                                {
                                    path = "/mount"
                                    access = WorkspaceAccess.ReadWrite
                                }
                                {
                                    path = "/mount/vendor"
                                    access = WorkspaceAccess.ReadOnly
                                }
                            ]

                        let scope =
                            { directory with
                                extraDirs = extraDirs
                                readOnlyExtraPaths = ExtraDir.readOnlyPaths extraDirs
                                protectedPaths = [ "/mount/.git/hooks" ]
                            }

                        let decide mode rules subject =
                            Permissions.decide mode EscalationPolicy.Ask rules scope subject

                        let ask =
                            { Permissions.empty with
                                ask = [ rule "read" ]
                            }

                        let deny = { ask with deny = [ rule "read" ] }

                        let readDecisions =
                            [
                                PermissionMode.Default, Decision.Ask
                                PermissionMode.Plan, Decision.Ask
                                PermissionMode.Bypass, Decision.Allow
                            ]

                        for path in [ "/mount/file"; "/mount/vendor/file"; "/work/readonly/file" ] do
                            Expect.equal
                                (decide PermissionMode.Default Permissions.empty (read path))
                                Decision.Allow
                                $"read {path} is in scope"

                            for mode, expected in readDecisions do
                                Expect.equal
                                    (decide mode ask (read path))
                                    expected
                                    $"the explicit ask in {mode} for {path}"

                                Expect.equal
                                    (decide mode deny (read path))
                                    (Decision.Deny "A deny rule blocks read.")
                                    $"the explicit deny in {mode} for {path}"

                        Expect.equal
                            (decide PermissionMode.Default Permissions.empty (edit "/mount/file"))
                            Decision.Allow
                            "a read-write extra expands edits"

                        Expect.equal
                            (decide PermissionMode.Default Permissions.empty (edit "/mount/.git/hooks/pre-commit"))
                            Decision.Ask
                            "a writable extra does not expand edits inside protected hooks"

                        let allow =
                            { Permissions.empty with
                                allow = [ rule "edit" ]
                            }

                        for path in [ "/mount/vendor/file"; "/work/readonly/file" ] do
                            for mode, _ in readDecisions do
                                let reason =
                                    if mode = PermissionMode.Plan then
                                        "Plan mode is read-only. Switch out of Plan mode to modify files."
                                    else
                                        "This extra directory is read-only."

                                Expect.equal
                                    (decide mode allow (edit path))
                                    (Decision.Deny reason)
                                    $"the nested read-only grant protects {path} in {mode}"

                        Expect.equal
                            (decide PermissionMode.Default Permissions.empty (read "/mounting/file"))
                            Decision.Ask
                            "a shared path prefix does not expand scope"

                    testCase "delegation takes the stricter mode and escalation in either order"
                    <| fun () ->
                        let verify restrict ordered =
                            for i, parent in List.indexed ordered do
                                for j, requested in List.indexed ordered do
                                    Expect.equal (restrict parent requested) ordered[min i j] "stronger choice"

                        verify
                            PermissionMode.restrict
                            [ PermissionMode.Plan; PermissionMode.Default; PermissionMode.Bypass ]

                        verify
                            EscalationPolicy.restrict
                            [ EscalationPolicy.Deny; EscalationPolicy.Ask; EscalationPolicy.Auto ]

                    testCase "Plan is read only and external approval precedes allow rules"
                    <| fun () ->
                        let mcp = subject "mcp__x__y" ToolEffect.HostOrExternal Target.Nothing

                        let rules =
                            { Permissions.empty with
                                allow = [ rule "mcp__*"; rule "edit"; rule "shell" ]
                            }

                        let plan policy =
                            Permissions.decide PermissionMode.Plan policy rules directory

                        for call in
                            [
                                edit "/work/a"
                                shell CommandScope.NetworkSandbox
                                shell CommandScope.Unsandboxed
                            ] do
                            match plan EscalationPolicy.Auto call with
                            | Decision.Deny _ -> ()
                            | decision -> failtestf "Plan allowed a write %O" decision

                        Expect.equal (plan EscalationPolicy.Auto mcp) Decision.Ask "one-time approval"

                        Expect.equal
                            (plan
                                EscalationPolicy.Auto
                                { mcp with
                                    effect = ToolEffect.ReadOnly
                                })
                            Decision.Allow
                            "trusted mount"

                        Expect.equal
                            (Permissions.decide PermissionMode.Default EscalationPolicy.Ask rules directory mcp)
                            Decision.Allow
                            "MCP wildcard"

                        Expect.equal (plan EscalationPolicy.Auto (read "/work/file")) Decision.Allow "workspace read"

                        Expect.equal
                            (plan
                                EscalationPolicy.Auto
                                (subject "web_fetch" ToolEffect.ControlledNetwork (Target.Url "https://example.org")))
                            Decision.Classify
                            "web fetch"

                    testCase "scoped shells have no durable grant and ask and deny are scope-specific"
                    <| fun () ->
                        for scope in
                            [
                                CommandScope.OfflineSandbox
                                CommandScope.NetworkSandbox
                                CommandScope.Unsandboxed
                            ] do
                            let call = shell scope
                            let scoped = rule $"shell({scope.key})"
                            let auto = Permissions.decide PermissionMode.Default EscalationPolicy.Auto

                            let allow =
                                { Permissions.empty with
                                    allow = [ rule "shell"; scoped ]
                                }

                            Expect.isNone (Permissions.suggest call) "no command suggestion"

                            Expect.equal
                                (auto allow directory call)
                                (if scope = CommandScope.OfflineSandbox then
                                     Decision.Allow
                                 else
                                     Decision.Classify)
                                scope.key

                            Expect.equal
                                (auto { allow with ask = [ scoped ] } directory call)
                                Decision.Ask
                                "explicit ask"

                            for mode in PermissionMode.Plan :: modes do
                                Expect.equal
                                    (Permissions.decide
                                        mode
                                        EscalationPolicy.Auto
                                        { allow with deny = [ scoped ] }
                                        directory
                                        call)
                                    (Decision.Deny "A deny rule blocks shell.")
                                    "deny wins"

                            let other =
                                if scope = CommandScope.NetworkSandbox then
                                    CommandScope.Unsandboxed
                                else
                                    CommandScope.NetworkSandbox

                            Expect.equal
                                (auto { allow with deny = [ scoped ] } directory (shell other))
                                Decision.Classify
                                "other scope"

                    testCase "Deny refuses protected reads, explicit asks, questions, Plan external and unruled calls"
                    <| fun () ->
                        let scope =
                            { directory with
                                deniedPaths = [ "/work/private" ]
                            }

                        let rules =
                            { Permissions.empty with
                                ask = [ rule "read(ask)" ]
                                allow = [ rule "read"; rule "mcp__*" ]
                            }

                        for call in
                            [
                                read "/work/private/file"
                                read "/work/ask"
                                subject "ask_user" ToolEffect.ReadOnly Target.Nothing
                                subject "mcp__x" ToolEffect.HostOrExternal Target.Nothing
                                subject "web_fetch" ToolEffect.ControlledNetwork (Target.Url "https://test.com")
                            ] do
                            match Permissions.decide PermissionMode.Plan EscalationPolicy.Deny rules scope call with
                            | Decision.Deny _ -> ()
                            | d -> failtestf "Unexpected decision %O" d

                    testCase "URL rules require the correct scheme, IDN host boundary, port and path"
                    <| fun () ->
                        let web url =
                            subject "web_fetch" ToolEffect.ControlledNetwork (Target.Url url)

                        let decide pattern url =
                            let rules =
                                { Permissions.empty with
                                    allow = [ rule ("web_fetch(" + pattern + ")") ]
                                }

                            Permissions.decide PermissionMode.Default EscalationPolicy.Ask rules directory (web url)

                        for pattern, url in
                            [
                                "example.com", "https://EXAMPLE.com./"
                                "example.com:8080", "http://example.com:8080/"
                                "https://*.example.com/docs/*", "https://docs.example.com/docs/api?ver=1"
                                "example.com/admin/*", "https://example.com//admin/users"
                                "xn--bcher-kva.example", "https://bücher.example/"
                                "bücher.example", "https://xn--bcher-kva.example/"
                                "[2606:4700::1111]:9443", "https://[2606:4700::1111]:9443/"
                                "*", "http://docs.example.org/"
                            ] do
                            Expect.equal (decide pattern url) Decision.Allow (pattern + " " + url)

                        for pattern, url in
                            [
                                "example.com", "https://example.com:8443/"
                                "*.example.com", "https://badexample.com/"
                                "*.example.com", "https://example.com/"
                                "https://example.com", "http://example.com/"
                                "example.com/docs/*", "https://example.com/blog/"
                                "evil.com", "https://good.com@evil.com/"
                                "evil.com", "https://@evil.com/"
                                "example.com:", "https://example.com/"
                                "*", "file:///path"
                            ] do
                            Expect.equal (decide pattern url) Decision.Ask (pattern + " " + url)

                        let target = web "https://bücher.example:8443/p?q=x"

                        Expect.equal
                            (Permissions.suggest target)
                            (Some [ rule "web_fetch(https://xn--bcher-kva.example:8443)" ])
                            "saved rule includes the scheme, host, and port"

                        let saved =
                            Permissions.suggest target
                            |> Option.defaultWith (fun () -> failtest "expected a rule")

                        let rules = { Permissions.empty with allow = saved }

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Ask
                                rules
                                directory
                                (web "http://bücher.example:8443/p"))
                            Decision.Ask
                            "an HTTPS approval grants no HTTP authority"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Auto
                                Permissions.empty
                                directory
                                target)
                            Decision.Classify
                            "Auto reviews network URLs"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Ask
                                Permissions.empty
                                directory
                                target)
                            Decision.Ask
                            "Ask requires approval"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Bypass
                                EscalationPolicy.Ask
                                Permissions.empty
                                directory
                                target)
                            Decision.Allow
                            "Bypass allows an ordinary URL"

                        let denied =
                            { Permissions.empty with
                                deny = [ rule "web_fetch(xn--bcher-kva.example:8443)" ]
                            }

                        match Permissions.decide PermissionMode.Bypass EscalationPolicy.Ask denied directory target with
                        | Decision.Deny _ -> ()
                        | decision -> failtestf "Deny must take precedence over bypass: %O" decision

                    testCase "URL parsing accepts canonical IP literals and rejects ambiguous authorities"
                    <| fun () ->
                        for raw in
                            [
                                "https://./"
                                "https://.../"
                                "https:///@example.com/"
                                "https:///example.com\\docs"
                                "http://127.0.0.1./"
                                "http://8.8.8.8./"
                                "http://0x08080808./"
                                "http://0x08080808/"
                                "http://134744072./"
                                "http://134744072/"
                                "http://010.010.010.010./"
                                "http://010.010.010.010/"
                                "http://[::ffff:8.8.8.8]/"
                            ] do
                            Expect.isNone (HttpTarget.tryParse raw) raw

                            Expect.isNone
                                (Permissions.suggest (subject "web_fetch" ToolEffect.ControlledNetwork (Target.Url raw)))
                                raw

                        for raw, expected in
                            [
                                "http://8.8.8.8:80/", "8.8.8.8"
                                "https://[2001:4860:4860:0:0:0:0:8888]/", "[2001:4860:4860::8888]"
                            ] do
                            Expect.equal (HttpTarget.tryParse raw |> Option.map HttpTarget.hostName) (Some expected) raw

                        Expect.equal
                            (HttpTarget.hostName (Uri "http://[::ffff:8.8.8.8]/"))
                            "8.8.8.8"
                            "canonical host comparison unwraps mapped addresses even outside the URL parser"

                    testCase "rules parse as tool or tool with pattern"
                    <| fun () ->
                        Expect.equal (Rule.parse "shell") (Ok { tool = "shell"; pattern = None }) "bare tool"

                        for pattern in [ "shell(npm run *)"; "shell(*)"; "shell(git)" ] do
                            match Rule.parse pattern with
                            | Error message -> Expect.stringContains message "permissions.classifier_allow" pattern
                            | Ok _ -> failtest pattern

                        Expect.isError (Rule.parse "shell(npm") "unclosed pattern"
                        Expect.isError (Rule.parse "(x)") "missing tool"

                    testCase "path globs keep single stars within one segment"
                    <| fun () ->
                        Expect.isTrue (Permissions.glob true "/work/src/*.fs" "/work/src/a.fs") "one segment"
                        Expect.isFalse (Permissions.glob true "/work/src/*.fs" "/work/src/x/a.fs") "no crossing"
                        Expect.isTrue (Permissions.glob true "/work/src/**" "/work/src/x/a.fs") "double star crosses"
                        Expect.isTrue (Permissions.glob false "npm *" "npm run test") "commands ignore segments"

                    testCase "ask_user honors deny but skips the wildcard ask rule"
                    <| fun () ->
                        let question = subject "ask_user" ToolEffect.ReadOnly Target.Nothing

                        let rules =
                            { Permissions.empty with
                                ask = [ rule "ask_user"; rule "*" ]
                            }

                        for mode in modes do
                            Expect.equal
                                (Permissions.decide mode EscalationPolicy.Ask rules directory question)
                                Decision.Allow
                                "question"

                            Expect.equal
                                (Permissions.decide
                                    mode
                                    EscalationPolicy.Ask
                                    { rules with
                                        deny = [ rule "ask_user" ]
                                    }
                                    directory
                                    question)
                                (Decision.Deny "A deny rule blocks ask_user.")
                                "explicit denial"

                    testCase "session history allows all modes and honors ask and deny rules"
                    <| fun () ->
                        let history = subject "session_query" ToolEffect.ReadOnly Target.Nothing

                        let ask =
                            { Permissions.empty with
                                ask = [ rule "session_query" ]
                            }

                        let deny =
                            { ask with
                                deny = [ rule "session_query" ]
                            }

                        for mode in modes do
                            let decide rules =
                                Permissions.decide mode EscalationPolicy.Ask rules directory history

                            Expect.equal (decide Permissions.empty) Decision.Allow "default in every mode"

                            Expect.equal
                                (decide ask)
                                (if mode = PermissionMode.Bypass then
                                     Decision.Allow
                                 else
                                     Decision.Ask)
                                "ask applies outside Bypass"

                            Expect.equal (decide deny) (Decision.Deny "A deny rule blocks session_query.") "deny wins"

                    testCase "many overlapping stars finish for matching and failing inputs"
                    <| fun () ->
                        let text = String.replicate 500 "a"
                        let pattern = String.replicate 40 "*a**a"

                        for segments in [ false; true ] do
                            Expect.isTrue (Permissions.glob segments (pattern + "*") text) "matching input"

                            Expect.isFalse
                                (Permissions.glob segments (pattern + "z") text)
                                "near miss with overlapping stars"

                        Expect.isTrue (Permissions.glob true "**a*b" "one/a/two/ab") "a later segment can match"
                        Expect.isFalse (Permissions.glob true "**a*b" "one/a/two/b") "the last single star cannot cross"

                    testCase "mode defaults follow the working directory"
                    <| fun () ->
                        let decide mode policy s =
                            Permissions.decide mode policy Permissions.empty directory s

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (read "/work/a.fs"))
                            Decision.Allow
                            "read inside"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (read "/etc/passwd"))
                            Decision.Ask
                            "read outside"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (read "/data/sessions/s/tasks/t.out"))
                            Decision.Allow
                            "Session files are readable"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (edit "/data/sessions/s/tasks/t.out"))
                            Decision.Ask
                            "Session files are not edited without a prompt"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (edit "/work/a.fs"))
                            Decision.Allow
                            "edit in Ask"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (edit "/etc/x"))
                            Decision.Ask
                            "edit outside"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (edit "/work/.git/hooks/pre-commit"))
                            Decision.Ask
                            "hooks require approval"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (edit "/work/state/config.json"))
                            Decision.Ask
                            "nested data requires approval"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Auto (edit "/work/a.fs"))
                            Decision.Allow
                            "Auto allows workspace edits"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Auto (edit "/work/state/config.json"))
                            Decision.Classify
                            "Auto classifies protected edits"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Ask (edit "/etc/x"))
                            Decision.Ask
                            "edit outside"

                        Expect.equal
                            (decide PermissionMode.Default EscalationPolicy.Auto (shell CommandScope.NetworkSandbox))
                            Decision.Classify
                            "Auto classifies"

                        Expect.equal
                            (decide PermissionMode.Bypass EscalationPolicy.Ask (shell CommandScope.NetworkSandbox))
                            Decision.Allow
                            "Bypass"

                    testCase "path rules resolve relative to the working directory"
                    <| fun () ->
                        let rules =
                            { Permissions.empty with
                                allow = [ rule "edit(src/**)"; rule "read(//etc/hosts)" ]
                            }

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Ask
                                rules
                                directory
                                (edit "/work/src/a/b.fs"))
                            Decision.Allow
                            "relative pattern"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Ask
                                rules
                                directory
                                (read "/etc/hosts"))
                            Decision.Allow
                            "absolute pattern"
                ]
            testList
                "suggestions/unit"
                [
                    testCase "paths and target-free tools suggest exact rules"
                    <| fun () ->
                        Expect.equal
                            (Permissions.suggest (edit "/elsewhere/src/a.fs")
                             |> Option.map (List.map Permissions.format))
                            (Some [ "edit(//elsewhere/src/a.fs)" ])
                            "an absolute path rule"

                        Expect.equal
                            (Permissions.suggest (subject "mcp__x__y" ToolEffect.HostOrExternal Target.Nothing)
                             |> Option.map (List.map Permissions.format))
                            (Some [ "mcp__x__y" ])
                            "the whole tool"

                        Expect.isNone (Permissions.suggest (read "/work/*.log")) "a wildcard is never saved"

                        let saved =
                            { Permissions.empty with
                                allow = (Permissions.suggest (edit "/elsewhere/src/a.fs")).Value
                            }

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Ask
                                saved
                                directory
                                (edit "/elsewhere/src/a.fs"))
                            Decision.Allow
                            "the saved path is allowed"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Default
                                EscalationPolicy.Ask
                                saved
                                directory
                                (edit "/elsewhere/src/b.fs"))
                            Decision.Ask
                            "another path still asks"
                ]
            testList
                "properties/unit"
                [
                    testCase "glob agrees with a reference matcher for bounded patterns"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll
                                (ArbMap.defaults |> ArbMap.arbitrary<bool * byte list * byte list>)
                                (fun (segments, pattern, text) ->
                                    let sample (alphabet: string) values =
                                        values
                                        |> List.truncate 12
                                        |> List.map (fun value -> alphabet[int value % alphabet.Length])
                                        |> List.toArray
                                        |> System.String

                                    let pattern = sample "ab/**" pattern
                                    let text = sample "ab/" text
                                    Permissions.glob segments pattern text = globReference segments pattern text)
                        )

                    testCase "deny rules decide in every mode"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (mode, rules, s) ->
                                let denied =
                                    { rules with
                                        deny = { tool = s.tool; pattern = None } :: rules.deny
                                    }

                                match Permissions.decide mode EscalationPolicy.Ask denied directory s with
                                | Decision.Deny _ -> true
                                | _ -> false)
                        )

                    testCase "Bypass ignores ask and allow rules"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (_, rules, subject) ->
                                let rules = { rules with deny = [] }

                                Permissions.decide PermissionMode.Bypass EscalationPolicy.Ask rules directory subject =
                                    Decision.Allow)
                        )

                    testCase "only Auto can classify and Deny never asks"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (mode, rules, subject) ->
                                let decide policy =
                                    Permissions.decide mode policy rules directory subject

                                decide EscalationPolicy.Ask <> Decision.Classify
                                && (match decide EscalationPolicy.Deny with
                                    | Decision.Allow
                                    | Decision.Deny _ -> true
                                    | Decision.Ask
                                    | Decision.Classify -> false))
                        )

                    testCase "adding an allow rule never turns an allowed call into a prompt"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (mode, rules, s) ->
                                let before = Permissions.decide mode EscalationPolicy.Ask rules directory s

                                let after =
                                    Permissions.decide
                                        mode
                                        EscalationPolicy.Ask
                                        { rules with
                                            allow = { tool = s.tool; pattern = None } :: rules.allow
                                        }
                                        directory
                                        s

                                before <> Decision.Allow || after = Decision.Allow)
                        )
                ]
        ]
