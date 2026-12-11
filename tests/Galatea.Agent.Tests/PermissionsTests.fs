module Galatea.Agent.PermissionsTests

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
        kind = kind
        target = target
    }

let private shell command =
    subject "shell" ToolKind.Shell (Target.Command(CommandScope.NetworkSandbox, command))

let private ineligibleShellSuffixes =
    [
        "$(printf helper)"
        "`printf helper`"
        "\"$(printf helper)\""
        "\"`printf helper`\""
        "<(printf helper)"
        ">(printf helper)"
        "'unclosed"
        "\"unclosed"
        "$\\\n(printf helper)"
        "# 'comment\nprintf $(printf helper) # comment'"
        "$'can\\'t' $(printf helper) 'text'"
        "$HOME"
        "\"$HOME\""
        "\\"
        "'line\nbreak'"
        "\"line\nbreak\""
        "(printf nested)"
        "{ printf grouped; }"
        "< input"
        "> output"
        ">> output"
        "&> output"
        "&>> output"
        ">&output"
        "<<< input"
        "<<EOF\n'$(printf helper)'\nEOF"
    ]

let private edit path =
    subject "edit" ToolKind.Edit (Target.Path path)

let private read path =
    subject "read" ToolKind.Read (Target.Path path)

let private modes =
    [ PermissionMode.Ask; PermissionMode.Auto; PermissionMode.Bypass ]

let private kinds =
    [
        ToolKind.Read
        ToolKind.Edit
        ToolKind.Shell
        ToolKind.Agent
        ToolKind.Harness
        ToolKind.External
    ]

let private targets =
    [
        Target.Path "/work/src/a.fs"
        Target.Path "/etc/passwd"
        Target.Command(CommandScope.OfflineSandbox, "npm test")
        Target.Command(CommandScope.OfflineSandbox, "rm -rf / && echo done")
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

/// Commands built from words, separators, and an occasional `*`, so suggestions meet compound and wildcard text.
let private arbitraryCommand =
    gen {
        let! words =
            Gen.listOfLength 3 (Gen.elements [ "npm"; "test"; "git"; "status"; "rm"; "-rf"; "*.log"; "echo" ])

        let! separators =
            Gen.listOfLength 2 (Gen.elements [ " "; " && "; " & "; " | "; "; "; " || " ])

        return String.concat "" [ words[0]; separators[0]; words[1]; separators[1]; words[2] ]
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
                                Permissions.decide PermissionMode.Auto Permissions.empty scope (read path)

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
                                (Permissions.decide PermissionMode.Ask Permissions.empty scope (edit candidate))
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
                                (Permissions.decide PermissionMode.Ask Permissions.empty scope (edit candidate))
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
                                Permissions.decide PermissionMode.Ask Permissions.empty scope (edit (target dir))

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
                                    PermissionMode.Ask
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
                                { ModelFixture.settings "model" [] PermissionMode.Ask with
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
                                Permissions.decide PermissionMode.Ask Permissions.empty scope (edit path)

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
                                Permissions.decide mode rules scope (read path)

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
                            (Permissions.decide PermissionMode.Auto Permissions.empty outside memory)
                            Decision.Allow
                            "project memory is an explicit read grant"

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Auto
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
                            Permissions.decide mode rules scope subject

                        let ask =
                            { Permissions.empty with
                                ask = [ rule "read" ]
                            }

                        let deny = { ask with deny = [ rule "read" ] }

                        let readDecisions =
                            [
                                PermissionMode.Ask, Decision.Ask
                                PermissionMode.Auto, Decision.Ask
                                PermissionMode.Plan, Decision.Ask
                                PermissionMode.Bypass, Decision.Allow
                            ]

                        for path in [ "/mount/file"; "/mount/vendor/file"; "/work/readonly/file" ] do
                            Expect.equal
                                (decide PermissionMode.Ask Permissions.empty (read path))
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
                            (decide PermissionMode.Ask Permissions.empty (edit "/mount/file"))
                            Decision.Allow
                            "a read-write extra expands edits"

                        Expect.equal
                            (decide PermissionMode.Ask Permissions.empty (edit "/mount/.git/hooks/pre-commit"))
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
                            (decide PermissionMode.Ask Permissions.empty (read "/mounting/file"))
                            Decision.Ask
                            "a shared path prefix does not expand scope"

                    testCase "delegation restricts to the stronger permission mode"
                    <| fun () ->
                        let modes =
                            [
                                PermissionMode.Plan
                                PermissionMode.Ask
                                PermissionMode.Auto
                                PermissionMode.Bypass
                            ]

                        for parent in modes do
                            for requested in modes do
                                let stronger = modes |> List.find (fun mode -> mode = parent || mode = requested)

                                Expect.equal
                                    (PermissionMode.restrict parent requested)
                                    stronger
                                    $"{parent} and {requested}"

                    testCase "Plan applies its read-only boundary before allow rules"
                    <| fun () ->
                        let rules =
                            { Permissions.empty with
                                allow =
                                    [
                                        rule "edit(**)"
                                        rule "shell(*)"
                                        rule "mcp__x__y"
                                        rule "web_fetch(example.com)"
                                    ]
                            }

                        let decide = Permissions.decide PermissionMode.Plan
                        let mcp = subject "mcp__x__y" ToolKind.External Target.Nothing

                        let offline =
                            subject "shell" ToolKind.Shell (Target.Command(CommandScope.OfflineSandbox, "ls"))

                        let web = subject "web_fetch" ToolKind.Read (Target.Url "https://example.com/guide")

                        Expect.equal
                            (decide rules directory (edit "/work/file"))
                            (Decision.Deny "Plan mode is read-only. Switch out of Plan mode to modify files.")
                            "allow cannot authorize an edit"

                        Expect.equal
                            (decide rules directory (shell "ls"))
                            (Decision.Deny "Plan mode keeps shell commands offline and read-only.")
                            "allow cannot authorize a network shell"

                        Expect.equal (decide rules directory mcp) Decision.Ask "MCP always needs approval"
                        Expect.equal (decide Permissions.empty directory offline) Decision.Allow "offline shell"
                        Expect.equal (decide rules directory (read "/work/file")) Decision.Allow "in-scope read"
                        Expect.equal (decide rules directory (read "/etc/hosts")) Decision.Ask "out-of-scope read"
                        Expect.equal (decide rules directory web) Decision.Allow "explicit fetch allow"
                        Expect.equal (decide Permissions.empty directory web) Decision.Ask "fetch needs approval"

                        Expect.equal
                            (decide { rules with deny = [ rule "edit" ] } directory (edit "/work/file"))
                            (Decision.Deny "A deny rule blocks edit.")
                            "deny wins"
                    testCase "shell modes distinguish command scope and never persist host authority"
                    <| fun () ->
                        let decide mode scope rules command =
                            subject "shell" ToolKind.Shell (Target.Command(scope, command))
                            |> Permissions.decide mode rules directory

                        let offline = CommandScope.OfflineSandbox
                        let network = CommandScope.NetworkSandbox
                        let host = CommandScope.Unsandboxed

                        let planDenied =
                            Decision.Deny "Plan mode keeps shell commands offline and read-only."

                        for mode, offlineDefault, networkDefault, hostDefault in
                            [
                                PermissionMode.Ask, Decision.Allow, Decision.Ask, Decision.Ask
                                PermissionMode.Auto, Decision.Allow, Decision.Classify, Decision.Classify
                                PermissionMode.Plan, Decision.Allow, planDenied, planDenied
                                PermissionMode.Bypass, Decision.Allow, Decision.Allow, Decision.Allow
                            ] do
                            for scope, expected in
                                [ offline, offlineDefault; network, networkDefault; host, hostDefault ] do
                                Expect.equal (decide mode scope Permissions.empty "pwd") expected "default decision"

                                for pattern in [ "shell"; "shell(*)"; "shell(pwd)" ] do
                                    let rules =
                                        { Permissions.empty with
                                            allow = [ rule pattern ]
                                        }

                                    let expected =
                                        if scope = host || (scope = network && mode = PermissionMode.Plan) then
                                            expected
                                        else
                                            Decision.Allow

                                    Expect.equal (decide mode scope rules "pwd") expected pattern

                                for command in [ "pwd && restricted"; "echo $variable" ] do
                                    let rules =
                                        { Permissions.empty with
                                            deny = [ rule "shell(restricted)" ]
                                        }

                                    Expect.equal
                                        (decide mode scope rules command)
                                        (Decision.Deny "A deny rule blocks shell.")
                                        command

                                    let rules =
                                        { Permissions.empty with
                                            ask = [ rule "shell(restricted)" ]
                                            allow = [ rule "shell" ]
                                        }

                                    let expected =
                                        match mode with
                                        | PermissionMode.Bypass -> Decision.Allow
                                        | PermissionMode.Plan when scope <> offline -> planDenied
                                        | _ -> Decision.Ask

                                    Expect.equal (decide mode scope rules command) expected command

                        Expect.isNone
                            (Permissions.suggest (subject "shell" ToolKind.Shell (Target.Command(host, "pwd"))))
                            "host calls have no persistent rule"

                    testCase "URL rules require the correct scheme, IDN host boundary, port and path"
                    <| fun () ->
                        let web url =
                            subject "web_fetch" ToolKind.Read (Target.Url url)

                        let decide pattern url =
                            let rules =
                                { Permissions.empty with
                                    allow = [ rule ("web_fetch(" + pattern + ")") ]
                                }

                            Permissions.decide PermissionMode.Ask rules directory (web url)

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
                            (Permissions.decide PermissionMode.Ask rules directory (web "http://bücher.example:8443/p"))
                            Decision.Ask
                            "an HTTPS approval grants no HTTP authority"

                        Expect.equal
                            (Permissions.decide PermissionMode.Auto Permissions.empty directory target)
                            Decision.Classify
                            "Auto reviews network URLs"

                        Expect.equal
                            (Permissions.decide PermissionMode.Ask Permissions.empty directory target)
                            Decision.Ask
                            "Ask requires approval"

                        Expect.equal
                            (Permissions.decide PermissionMode.Bypass Permissions.empty directory target)
                            Decision.Allow
                            "Bypass allows an ordinary URL"

                        let denied =
                            { Permissions.empty with
                                deny = [ rule "web_fetch(xn--bcher-kva.example:8443)" ]
                            }

                        match Permissions.decide PermissionMode.Bypass denied directory target with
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
                            Expect.isNone (Permissions.tryHttpUri raw) raw
                            Expect.isNone (Permissions.suggest (subject "web_fetch" ToolKind.Read (Target.Url raw))) raw

                        for raw, expected in
                            [
                                "http://8.8.8.8:80/", "8.8.8.8"
                                "https://[2001:4860:4860:0:0:0:0:8888]/", "[2001:4860:4860::8888]"
                            ] do
                            Expect.equal
                                (Permissions.tryHttpUri raw |> Option.map Permissions.urlHost)
                                (Some expected)
                                raw

                        Expect.equal
                            (Permissions.urlHost (Uri "http://[::ffff:8.8.8.8]/"))
                            "8.8.8.8"
                            "canonical host comparison unwraps mapped addresses even outside the URL parser"

                    testCase "rules parse as tool or tool with pattern"
                    <| fun () ->
                        Expect.equal (Rule.parse "shell") (Ok { tool = "shell"; pattern = None }) "bare tool"

                        Expect.equal
                            (Rule.parse "shell(npm run *)")
                            (Ok
                                {
                                    tool = "shell"
                                    pattern = Some "npm run *"
                                })
                            "pattern"

                        Expect.isError (Rule.parse "shell(npm") "unclosed pattern"
                        Expect.isError (Rule.parse "(x)") "missing tool"

                    testCase "path globs keep single stars within one segment"
                    <| fun () ->
                        Expect.isTrue (Permissions.glob true "/work/src/*.fs" "/work/src/a.fs") "one segment"
                        Expect.isFalse (Permissions.glob true "/work/src/*.fs" "/work/src/x/a.fs") "no crossing"
                        Expect.isTrue (Permissions.glob true "/work/src/**" "/work/src/x/a.fs") "double star crosses"
                        Expect.isTrue (Permissions.glob false "npm *" "npm run test") "commands ignore segments"

                    testCase "commands split at operators outside quotes"
                    <| fun () ->
                        Expect.equal
                            (Permissions.commandParts "npm test && rm -rf x | tee 'a;b' ; echo \"c||d\"")
                            [ "npm test"; "rm -rf x"; "tee 'a;b'"; "echo \"c||d\"" ]
                            "compound command"

                    testCase "background operators separate commands and ampersand redirections stay intact"
                    <| fun () ->
                        for redirection in [ "2>&1"; ">&2"; "<&0"; "&>out"; "&>>out" ] do
                            let first = "git status " + redirection
                            let command = first + " & curl example.invalid"

                            Expect.equal
                                (Permissions.commandParts command)
                                [ first; "curl example.invalid" ]
                                redirection

                            let rules =
                                { Permissions.empty with
                                    allow = [ rule "shell(git status*)" ]
                                }

                            let decide text =
                                Permissions.decide PermissionMode.Ask rules directory (shell text)

                            let expected =
                                if redirection.StartsWith("&>") then
                                    Decision.Ask
                                else
                                    Decision.Allow

                            Expect.equal (decide first) expected "only descriptor duplication is eligible"

                            Expect.equal
                                (decide command)
                                Decision.Ask
                                "the background separator exposes the next command"

                        Expect.equal
                            (Permissions.commandParts "git status&curl example.invalid")
                            [ "git status"; "curl example.invalid" ]
                            "the separator needs no surrounding space"

                        Expect.equal
                            (Permissions.commandParts "git status \\>& curl example.invalid")
                            [ "git status \\>"; "curl example.invalid" ]
                            "an escaped angle bracket does not start a redirection"

                    testCase "double-quoted escapes preserve quote boundaries and literal substitution markers"
                    <| fun () ->
                        let first = "printf \"left\\\" & middle \\\\ \\$(literal) \\`literal\\` right\""
                        let next = "echo ready"
                        let command = first + " & " + next
                        Expect.equal (Permissions.commandParts command) [ first; next ] "the escaped quote stays open"

                        let saved =
                            Permissions.suggest (shell command)
                            |> Option.defaultWith (fun () -> failtest "expected exact rules")

                        let rules = { Permissions.empty with allow = saved }

                        Expect.equal
                            (Permissions.decide PermissionMode.Ask rules directory (shell command))
                            Decision.Allow
                            "literal escapes allow"

                        let singleQuoted = shell "printf '$(literal) `literal` <(literal) &'"

                        Expect.isSome
                            (Permissions.suggest singleQuoted)
                            "single quotes keep substitution markers literal"

                        Expect.isSome
                            (Permissions.suggest (shell "'$literal'"))
                            "a quoted command word can contain a literal dollar"

                    testCase "substitutions and unclosed quotes skip allow rules while deny and ask still apply"
                    <| fun () ->
                        for suffix in ineligibleShellSuffixes do
                            let command = shell ("git status " + suffix)

                            for allow in [ rule "shell(git status*)"; rule "shell" ] do
                                let rules =
                                    { Permissions.empty with
                                        allow = [ allow ]
                                    }

                                Expect.equal
                                    (Permissions.decide PermissionMode.Ask rules directory command)
                                    Decision.Ask
                                    suffix

                                Expect.isNone (Permissions.suggest command) suffix

                                let matching = rule "shell(git status*)"

                                let decide rules =
                                    Permissions.decide PermissionMode.Ask rules directory command

                                Expect.equal
                                    (decide { rules with ask = [ matching ] })
                                    Decision.Ask
                                    "the ask rule applies"

                                match decide { rules with deny = [ matching ] } with
                                | Decision.Deny _ -> ()
                                | other -> failtestf "expected Deny for %s, got %O" suffix other

                    testCase "deny and ask see commands behind shell syntax in every mode"
                    <| fun () ->
                        let matching = rule "shell(blocked *)"

                        for command in
                            [
                                "(blocked argument)"
                                "{ blocked argument; }"
                                "> output blocked argument"
                                "3<input CONFIG='two words' >'output path' blocked argument"
                                "CONFIG=value \"blocked\" argument"
                                "'blocked' argument"
                                "\\blocked argument"
                                "bl'ock'\\ed argument"
                                "echo \"$(printf '%s' $(blocked argument))\""
                                "echo \"`blocked argument`\""
                                "cat <<EOF\n$(blocked argument)\nEOF"
                            ] do
                            for mode in modes do
                                let decide rules =
                                    Permissions.decide mode rules directory (shell command)

                                Expect.equal
                                    (decide
                                        { Permissions.empty with
                                            ask = [ matching ]
                                        })
                                    (if mode = PermissionMode.Bypass then
                                         Decision.Allow
                                     else
                                         Decision.Ask)
                                    command

                                Expect.equal
                                    (decide
                                        { Permissions.empty with
                                            deny = [ matching ]
                                        })
                                    (Decision.Deny "A deny rule blocks shell.")
                                    command

                        let unrelated =
                            { Permissions.empty with
                                deny = [ matching ]
                            }

                        Expect.equal
                            (Permissions.decide
                                PermissionMode.Bypass
                                unrelated
                                directory
                                (shell "CONFIG='value' >'output path' 'printf' ok"))
                            Decision.Allow
                            "ordinary redirections and quoting still resolve a command"

                    testCase "deny and ask handle assignments, quoted arguments and dollar syntax consistently"
                    <| fun () ->
                        let examples =
                            [
                                "blocked *", "FOO+=bar blocked arg"
                                "blocked *", "A[0]=1 blocked arg"
                                "blocked *", "<<<$'a\\'b'x blocked arg"
                                "git push *", "git \"push\" --force"
                                "git push *", "git 'push' --force"
                                "git push *", "git $'push' --force"
                                "git push *", "X=push; git $X --force"
                                "git push *", "git \"$X\" --force"
                            ]

                        for pattern, command in examples do
                            let offline =
                                subject "shell" ToolKind.Shell (Target.Command(CommandScope.OfflineSandbox, command))

                            let matching = rule ("shell(" + pattern + ")")

                            let deny =
                                { Permissions.empty with
                                    deny = [ matching ]
                                }

                            let ask =
                                { Permissions.empty with
                                    ask = [ matching ]
                                }

                            for mode in modes do
                                let expected =
                                    if mode = PermissionMode.Bypass then
                                        Decision.Allow
                                    else
                                        Decision.Ask

                                Expect.equal
                                    (Permissions.decide mode deny directory offline)
                                    (Decision.Deny "A deny rule blocks shell.")
                                    command

                                Expect.equal (Permissions.decide mode ask directory offline) expected command

                        let deny =
                            { Permissions.empty with
                                deny = [ rule "shell(git push *)" ]
                            }

                        for command in [ "printf '$X'"; "printf \$X"; "FOO+=bar printf '%s' ok" ] do
                            Expect.equal
                                (Permissions.decide PermissionMode.Bypass deny directory (shell command))
                                Decision.Allow
                                command

                    testCase "ask_user honors deny but skips the wildcard ask rule"
                    <| fun () ->
                        let question = subject "ask_user" ToolKind.Harness Target.Nothing

                        let rules =
                            { Permissions.empty with
                                ask = [ rule "ask_user"; rule "*" ]
                            }

                        for mode in modes do
                            Expect.equal (Permissions.decide mode rules directory question) Decision.Allow "question"

                            Expect.equal
                                (Permissions.decide
                                    mode
                                    { rules with
                                        deny = [ rule "ask_user" ]
                                    }
                                    directory
                                    question)
                                (Decision.Deny "A deny rule blocks ask_user.")
                                "explicit denial"

                    testCase "session history allows all modes and honors ask and deny rules"
                    <| fun () ->
                        let history = subject "session_query" ToolKind.Harness Target.Nothing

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
                                Permissions.decide mode rules directory history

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

                    testCase "an allow rule must cover every part of a compound command"
                    <| fun () ->
                        let rules =
                            { Permissions.empty with
                                allow = [ rule "shell(npm *)" ]
                            }

                        let decide command =
                            Permissions.decide PermissionMode.Ask rules directory (shell command)

                        Expect.equal (decide "npm test") Decision.Allow "covered"
                        Expect.equal (decide "npm test && curl evil") Decision.Ask "partly covered"

                    testCase "a deny rule matching any part of a command denies it"
                    <| fun () ->
                        let rules =
                            { Permissions.empty with
                                deny = [ rule "shell(rm *)" ]
                                allow = [ rule "shell" ]
                            }

                        match Permissions.decide PermissionMode.Bypass rules directory (shell "ls; rm -rf x") with
                        | Decision.Deny _ -> ()
                        | other -> failtestf "expected Deny, got %O" other

                    testCase "mode defaults follow the working directory"
                    <| fun () ->
                        let decide mode s =
                            Permissions.decide mode Permissions.empty directory s

                        Expect.equal (decide PermissionMode.Ask (read "/work/a.fs")) Decision.Allow "read inside"
                        Expect.equal (decide PermissionMode.Ask (read "/etc/passwd")) Decision.Ask "read outside"

                        Expect.equal
                            (decide PermissionMode.Ask (read "/data/sessions/s/tasks/t.out"))
                            Decision.Allow
                            "Session files are readable"

                        Expect.equal
                            (decide PermissionMode.Ask (edit "/data/sessions/s/tasks/t.out"))
                            Decision.Ask
                            "Session files are not edited without a prompt"

                        Expect.equal (decide PermissionMode.Ask (edit "/work/a.fs")) Decision.Allow "edit in Ask"
                        Expect.equal (decide PermissionMode.Ask (edit "/etc/x")) Decision.Ask "edit outside"

                        Expect.equal
                            (decide PermissionMode.Ask (edit "/work/.git/hooks/pre-commit"))
                            Decision.Ask
                            "hooks require approval"

                        Expect.equal
                            (decide PermissionMode.Ask (edit "/work/state/config.json"))
                            Decision.Ask
                            "nested data requires approval"

                        Expect.equal
                            (decide PermissionMode.Auto (edit "/work/a.fs"))
                            Decision.Allow
                            "Auto allows workspace edits"

                        Expect.equal
                            (decide PermissionMode.Auto (edit "/work/state/config.json"))
                            Decision.Classify
                            "Auto classifies protected edits"

                        Expect.equal (decide PermissionMode.Ask (edit "/etc/x")) Decision.Ask "edit outside"
                        Expect.equal (decide PermissionMode.Auto (shell "make")) Decision.Classify "Auto classifies"
                        Expect.equal (decide PermissionMode.Bypass (shell "make")) Decision.Allow "Bypass"

                    testCase "offline commands run without a prompt unless a rule asks"
                    <| fun () ->
                        let sandboxed =
                            subject "shell" ToolKind.Shell (Target.Command(CommandScope.OfflineSandbox, "make"))

                        let decide mode rules =
                            Permissions.decide mode rules directory sandboxed

                        Expect.equal (decide PermissionMode.Ask Permissions.empty) Decision.Allow "Default"

                        Expect.equal
                            (decide PermissionMode.Auto Permissions.empty)
                            Decision.Allow
                            "Auto needs no classifier"

                        Expect.equal
                            (decide
                                PermissionMode.Ask
                                { Permissions.empty with
                                    ask = [ rule "shell(make)" ]
                                })
                            Decision.Ask
                            "an ask rule still prompts"

                    testCase "path rules resolve relative to the working directory"
                    <| fun () ->
                        let rules =
                            { Permissions.empty with
                                allow = [ rule "edit(src/**)"; rule "read(//etc/hosts)" ]
                            }

                        Expect.equal
                            (Permissions.decide PermissionMode.Ask rules directory (edit "/work/src/a/b.fs"))
                            Decision.Allow
                            "relative pattern"

                        Expect.equal
                            (Permissions.decide PermissionMode.Ask rules directory (read "/etc/hosts"))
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
                            (Permissions.suggest (subject "mcp__x__y" ToolKind.External Target.Nothing)
                             |> Option.map (List.map Permissions.format))
                            (Some [ "mcp__x__y" ])
                            "the whole tool"

                        Expect.isNone (Permissions.suggest (shell "rm *.log")) "a wildcard is never saved"

                        let saved =
                            { Permissions.empty with
                                allow = (Permissions.suggest (edit "/elsewhere/src/a.fs")).Value
                            }

                        Expect.equal
                            (Permissions.decide PermissionMode.Ask saved directory (edit "/elsewhere/src/a.fs"))
                            Decision.Allow
                            "the saved path is allowed"

                        Expect.equal
                            (Permissions.decide PermissionMode.Ask saved directory (edit "/elsewhere/src/b.fs"))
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

                    testCase "a background command needs its own allow rule, even after a redirection"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll (ArbMap.defaults |> ArbMap.arbitrary<byte * byte>) (fun (spacing, redirect) ->
                                let spaces = String.replicate (int spacing % 5) " "
                                let redirects = [| "2>&1"; ">&2"; "<&0"; "&>out"; "&>>out" |]
                                let first = "git status " + redirects[int redirect % redirects.Length]
                                let next = "curl example.invalid"
                                let command = first + spaces + "&" + spaces + next

                                let rules =
                                    { Permissions.empty with
                                        allow = [ rule "shell(git status*)" ]
                                    }

                                Permissions.commandParts command = [ first; next ]
                                && Permissions.decide PermissionMode.Ask rules directory (shell command) = Decision.Ask)
                        )

                    testCase "unsafe syntax inhibits allow rules across a compound command"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll (ArbMap.defaults |> ArbMap.arbitrary<byte * bool>) (fun (choice, bare) ->
                                let suffix = ineligibleShellSuffixes[int choice % ineligibleShellSuffixes.Length]
                                let command = shell ("echo ready & git status " + suffix)

                                let allow =
                                    if bare then
                                        [ rule "shell" ]
                                    else
                                        [ rule "shell(echo ready)"; rule "shell(git status*)" ]

                                let rules = { Permissions.empty with allow = allow }

                                Permissions.suggest command = None
                                && Permissions.decide PermissionMode.Ask rules directory command = Decision.Ask)
                        )

                    testCase "restrictive matching survives independent assignments, redirects, and command quoting"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll
                                (ArbMap.defaults |> ArbMap.arbitrary<byte * byte * bool>)
                                (fun (space, form, redirected) ->
                                    let space = String.replicate (1 + int space % 5) " "
                                    let forms = [| "blocked"; "'blocked'"; "\"blocked\""; "\\blocked"; "blo'ck'ed" |]

                                    let command =
                                        String.concat
                                            space
                                            [
                                                if redirected then
                                                    "2>'test output'"
                                                "NAME='literal value'"
                                                forms[int form % forms.Length]
                                                "argument"
                                            ]

                                    let rule = rule "shell(blocked argument)"

                                    let deny =
                                        { Permissions.empty with
                                            deny = [ rule ]
                                        }

                                    let ask =
                                        { Permissions.empty with
                                            ask = [ rule ]
                                        }

                                    Permissions.decide PermissionMode.Bypass deny directory (shell command) =
                                        Decision.Deny "A deny rule blocks shell."
                                    && Permissions.decide PermissionMode.Auto ask directory (shell command) =
                                        Decision.Ask)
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

                                match Permissions.decide mode denied directory s with
                                | Decision.Deny _ -> true
                                | _ -> false)
                        )

                    testCase "Bypass ignores ask and allow rules"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (_, rules, subject) ->
                                let rules = { rules with deny = [] }
                                Permissions.decide PermissionMode.Bypass rules directory subject = Decision.Allow)
                        )

                    testCase "a suggested rule allows exactly the suggested command in default mode"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCommand (fun command ->
                                let call = shell command

                                match Permissions.suggest call with
                                | None -> command.Contains '*'
                                | Some rules ->
                                    let saved =
                                        { Permissions.empty with
                                            allow = rules |> List.map (Permissions.format >> rule)
                                        }

                                    Permissions.decide PermissionMode.Ask saved directory call = Decision.Allow
                                    && Permissions.decide
                                        PermissionMode.Ask
                                        saved
                                        directory
                                        (shell (command + " && curl evil"))
                                       <> Decision.Allow)
                        )

                    testCase "suggested rules never override a deny rule"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCommand (fun command ->
                                let call = shell command

                                match Permissions.suggest call with
                                | None -> true
                                | Some rules ->
                                    let saved =
                                        { Permissions.empty with
                                            allow = rules
                                            deny = [ { tool = "shell"; pattern = None } ]
                                        }

                                    match Permissions.decide PermissionMode.Ask saved directory call with
                                    | Decision.Deny _ -> true
                                    | _ -> false)
                        )

                    testCase "only Auto mode asks for classification"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (mode, rules, s) ->
                                Permissions.decide mode rules directory s <> Decision.Classify
                                || mode = PermissionMode.Auto)
                        )

                    testCase "adding an allow rule never turns an allowed call into a prompt"
                    <| fun () ->
                        Check.One(
                            config,
                            Prop.forAll arbitraryCase (fun (mode, rules, s) ->
                                let before = Permissions.decide mode rules directory s

                                let after =
                                    Permissions.decide
                                        mode
                                        { rules with
                                            allow = { tool = s.tool; pattern = None } :: rules.allow
                                        }
                                        directory
                                        s

                                before <> Decision.Allow || after = Decision.Allow)
                        )
                ]
        ]
