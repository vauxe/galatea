module Galatea.Agent.PermissionsTests

open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Agent

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(300).WithEndSize(30).WithQuietOnSuccess(true)

let private directory =
    { directory = "/work"
      sessionDirectory = "/data/sessions/s"
      readablePaths = []
      protectedPaths = [ "/work/.git/hooks"; "/work/state" ]
      home = "/home/user" }

let private rule text =
    match Rule.parse text with
    | Ok rule -> rule
    | Error message -> failtest message

let private subject tool kind target =
    { tool = tool
      kind = kind
      target = target }

let private shell command =
    subject "shell" ToolKind.Execute (Target.Command command)

let private ineligibleShellSuffixes =
    [ "$(printf helper)"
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
      "<<EOF\n'$(printf helper)'\nEOF" ]

let private edit path =
    subject "edit" ToolKind.Edit (Target.Path path)

let private read path =
    subject "read" ToolKind.Read (Target.Path path)

let private modes =
    [ PermissionMode.Default
      PermissionMode.AcceptEdits
      PermissionMode.Plan
      PermissionMode.Auto
      PermissionMode.Bypass ]

let private kinds =
    [ ToolKind.Read
      ToolKind.Edit
      ToolKind.Execute
      ToolKind.Sandboxed
      ToolKind.Agent
      ToolKind.Harness
      ToolKind.External ]

let private targets =
    [ Target.Path "/work/src/a.fs"
      Target.Path "/etc/passwd"
      Target.Command "npm test"
      Target.Command "rm -rf / && echo done"
      Target.Nothing ]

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
            { deny = deny
              ask = ask
              allow = allow },
            subject tool kind target
    }
    |> Arb.fromGen

/// Commands built from words, separators, and an occasional `*`, so suggestions meet compound and wildcard text.
let private arbitraryCommand =
    gen {
        let! words = Gen.listOfLength 3 (Gen.elements [ "npm"; "test"; "git"; "status"; "rm"; "-rf"; "*.log"; "echo" ])
        let! separators = Gen.listOfLength 2 (Gen.elements [ " "; " && "; " & "; " | "; "; "; " || " ])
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
        [ testList
              "unit"
              [ testCase "rules parse as tool or tool with pattern"
                <| fun () ->
                    Expect.equal (Rule.parse "shell") (Ok { tool = "shell"; pattern = None }) "bare tool"

                    Expect.equal
                        (Rule.parse "shell(npm run *)")
                        (Ok
                            { tool = "shell"
                              pattern = Some "npm run *" })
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
                        Expect.equal (Permissions.commandParts command) [ first; "curl example.invalid" ] redirection

                        let rules =
                            { Permissions.empty with
                                allow = [ rule "shell(git status*)" ] }

                        let decide text =
                            Permissions.decide PermissionMode.Default rules directory (shell text)

                        let expected =
                            if redirection.StartsWith("&>") then
                                Decision.Ask
                            else
                                Decision.Allow

                        Expect.equal (decide first) expected "only descriptor duplication is eligible"
                        Expect.equal (decide command) Decision.Ask "the background separator exposes the next command"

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
                        (Permissions.decide PermissionMode.Default rules directory (shell command))
                        Decision.Allow
                        "literal escapes allow"

                    let singleQuoted = shell "printf '$(literal) `literal` <(literal) &'"
                    Expect.isSome (Permissions.suggest singleQuoted) "single quotes keep substitution markers literal"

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
                                    allow = [ allow ] }

                            Expect.equal
                                (Permissions.decide PermissionMode.Default rules directory command)
                                Decision.Ask
                                suffix

                            Expect.isNone (Permissions.suggest command) suffix

                            let matching = rule "shell(git status*)"

                            let decide rules =
                                Permissions.decide PermissionMode.Bypass rules directory command

                            Expect.equal (decide { rules with ask = [ matching ] }) Decision.Ask "the ask rule applies"

                            match decide { rules with deny = [ matching ] } with
                            | Decision.Deny _ -> ()
                            | other -> failtestf "expected Deny for %s, got %A" suffix other

                testCase "deny and ask see commands behind shell syntax in every mode"
                <| fun () ->
                    let matching = rule "shell(blocked *)"

                    for command in
                        [ "(blocked argument)"
                          "{ blocked argument; }"
                          "> output blocked argument"
                          "3<input CONFIG='two words' >'output path' blocked argument"
                          "CONFIG=value \"blocked\" argument"
                          "'blocked' argument"
                          "\\blocked argument"
                          "bl'ock'\\ed argument"
                          "echo \"$(printf '%s' $(blocked argument))\""
                          "echo \"`blocked argument`\""
                          "cat <<EOF\n$(blocked argument)\nEOF" ] do
                        for mode in [ PermissionMode.Bypass; PermissionMode.Auto ] do
                            let decide rules =
                                Permissions.decide mode rules directory (shell command)

                            Expect.equal
                                (decide
                                    { Permissions.empty with
                                        ask = [ matching ] })
                                Decision.Ask
                                command

                            Expect.equal
                                (decide
                                    { Permissions.empty with
                                        deny = [ matching ] })
                                (Decision.Deny "A deny rule blocks shell.")
                                command

                    let unrelated =
                        { Permissions.empty with
                            deny = [ matching ] }

                    Expect.equal
                        (Permissions.decide
                            PermissionMode.Bypass
                            unrelated
                            directory
                            (shell "CONFIG='value' >'output path' 'printf' ok"))
                        Decision.Allow
                        "ordinary redirections and quoting still resolve a command"

                testCase "ask_user honors deny but skips the wildcard ask rule"
                <| fun () ->
                    let question = subject "ask_user" ToolKind.Harness Target.Nothing

                    let rules =
                        { Permissions.empty with
                            ask = [ rule "ask_user"; rule "*" ] }

                    for mode in modes do
                        Expect.equal (Permissions.decide mode rules directory question) Decision.Allow "question"

                        Expect.equal
                            (Permissions.decide
                                mode
                                { rules with
                                    deny = [ rule "ask_user" ] }
                                directory
                                question)
                            (Decision.Deny "A deny rule blocks ask_user.")
                            "explicit denial"

                testCase "session history allows all modes and honors ask and deny rules"
                <| fun () ->
                    let history = subject "session_history" ToolKind.Harness Target.Nothing

                    let ask =
                        { Permissions.empty with
                            ask = [ rule "session_history" ] }

                    let deny =
                        { ask with
                            deny = [ rule "session_history" ] }

                    for mode in modes do
                        let decide rules =
                            Permissions.decide mode rules directory history

                        Expect.equal (decide Permissions.empty) Decision.Allow "default in every mode"
                        Expect.equal (decide ask) Decision.Ask "ask applies to history"
                        Expect.equal (decide deny) (Decision.Deny "A deny rule blocks session_history.") "deny wins"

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
                            allow = [ rule "shell(npm *)" ] }

                    let decide command =
                        Permissions.decide PermissionMode.Default rules directory (shell command)

                    Expect.equal (decide "npm test") Decision.Allow "covered"
                    Expect.equal (decide "npm test && curl evil") Decision.Ask "partly covered"

                testCase "a deny rule matching any part of a command denies it"
                <| fun () ->
                    let rules =
                        { Permissions.empty with
                            deny = [ rule "shell(rm *)" ]
                            allow = [ rule "shell" ] }

                    match Permissions.decide PermissionMode.Bypass rules directory (shell "ls; rm -rf x") with
                    | Decision.Deny _ -> ()
                    | other -> failtestf "expected Deny, got %A" other

                testCase "mode defaults follow the working directory"
                <| fun () ->
                    let decide mode s =
                        Permissions.decide mode Permissions.empty directory s

                    Expect.equal (decide PermissionMode.Default (read "/work/a.fs")) Decision.Allow "read inside"
                    Expect.equal (decide PermissionMode.Default (read "/etc/passwd")) Decision.Ask "read outside"

                    Expect.equal
                        (decide PermissionMode.Default (read "/data/sessions/s/tasks/t.out"))
                        Decision.Allow
                        "Session files are readable"

                    Expect.equal
                        (decide PermissionMode.AcceptEdits (edit "/data/sessions/s/tasks/t.out"))
                        Decision.Ask
                        "Session files are not edited without a prompt"

                    Expect.equal (decide PermissionMode.Default (edit "/work/a.fs")) Decision.Allow "edit in Default"
                    Expect.equal (decide PermissionMode.AcceptEdits (edit "/work/a.fs")) Decision.Allow "AcceptEdits"
                    Expect.equal (decide PermissionMode.Default (edit "/etc/x")) Decision.Ask "edit outside"

                    Expect.equal
                        (decide PermissionMode.Default (edit "/work/.git/hooks/pre-commit"))
                        Decision.Ask
                        "hooks require approval"

                    Expect.equal
                        (decide PermissionMode.Default (edit "/work/state/config.json"))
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

                    Expect.equal (decide PermissionMode.AcceptEdits (edit "/etc/x")) Decision.Ask "edit outside"
                    Expect.equal (decide PermissionMode.Auto (shell "make")) Decision.Classify "Auto classifies"
                    Expect.equal (decide PermissionMode.Bypass (shell "make")) Decision.Allow "Bypass"

                testCase "sandboxed commands run without a prompt except in Plan mode or under a rule"
                <| fun () ->
                    let sandboxed = subject "shell" ToolKind.Sandboxed (Target.Command "make")

                    let decide mode rules =
                        Permissions.decide mode rules directory sandboxed

                    Expect.equal (decide PermissionMode.Default Permissions.empty) Decision.Allow "Default"

                    Expect.equal
                        (decide PermissionMode.Auto Permissions.empty)
                        Decision.Allow
                        "Auto needs no classifier"

                    match decide PermissionMode.Plan Permissions.empty with
                    | Decision.Deny _ -> ()
                    | other -> failtestf "Plan must deny, got %A" other

                    Expect.equal
                        (decide
                            PermissionMode.Default
                            { Permissions.empty with
                                ask = [ rule "shell(make)" ] })
                        Decision.Ask
                        "an ask rule still prompts"

                testCase "path rules resolve relative to the working directory"
                <| fun () ->
                    let rules =
                        { Permissions.empty with
                            allow = [ rule "edit(src/**)"; rule "read(//etc/hosts)" ] }

                    Expect.equal
                        (Permissions.decide PermissionMode.Default rules directory (edit "/work/src/a/b.fs"))
                        Decision.Allow
                        "relative pattern"

                    Expect.equal
                        (Permissions.decide PermissionMode.Default rules directory (read "/etc/hosts"))
                        Decision.Allow
                        "absolute pattern" ]
          testList
              "suggestions/unit"
              [ testCase "paths and target-free tools suggest exact rules"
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
                            allow = (Permissions.suggest (edit "/elsewhere/src/a.fs")).Value }

                    Expect.equal
                        (Permissions.decide PermissionMode.Default saved directory (edit "/elsewhere/src/a.fs"))
                        Decision.Allow
                        "the saved path is allowed"

                    Expect.equal
                        (Permissions.decide PermissionMode.Default saved directory (edit "/elsewhere/src/b.fs"))
                        Decision.Ask
                        "another path still asks" ]
          testList
              "properties/unit"
              [ testCase "glob agrees with a reference matcher for bounded patterns"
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
                                    allow = [ rule "shell(git status*)" ] }

                            Permissions.commandParts command = [ first; next ]
                            && Permissions.decide PermissionMode.Default rules directory (shell command) = Decision.Ask)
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
                            && Permissions.decide PermissionMode.Default rules directory command = Decision.Ask)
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
                                        [ if redirected then
                                              "2>'test output'"
                                          "NAME='literal value'"
                                          forms[int form % forms.Length]
                                          "argument" ]

                                let rule = rule "shell(blocked argument)"

                                let deny =
                                    { Permissions.empty with
                                        deny = [ rule ] }

                                let ask =
                                    { Permissions.empty with
                                        ask = [ rule ] }

                                Permissions.decide PermissionMode.Bypass deny directory (shell command) = Decision.Deny
                                    "A deny rule blocks shell."
                                && Permissions.decide PermissionMode.Auto ask directory (shell command) = Decision.Ask)
                    )

                testCase "deny rules decide in every mode"
                <| fun () ->
                    Check.One(
                        config,
                        Prop.forAll arbitraryCase (fun (mode, rules, s) ->
                            let denied =
                                { rules with
                                    deny = { tool = s.tool; pattern = None } :: rules.deny }

                            match Permissions.decide mode denied directory s with
                            | Decision.Deny _ -> true
                            | _ -> false)
                    )

                testCase "Plan never allows edits or commands"
                <| fun () ->
                    Check.One(
                        config,
                        Prop.forAll arbitraryCase (fun (_, rules, s) ->
                            let decision = Permissions.decide PermissionMode.Plan rules directory s

                            (s.kind <> ToolKind.Edit
                             && s.kind <> ToolKind.Execute
                             && s.kind <> ToolKind.Sandboxed)
                            || (match decision with
                                | Decision.Deny _ -> true
                                | _ -> false))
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
                                        allow = rules |> List.map (Permissions.format >> rule) }

                                Permissions.decide PermissionMode.Default saved directory call = Decision.Allow
                                && Permissions.decide
                                    PermissionMode.Default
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
                                        deny = [ { tool = "shell"; pattern = None } ] }

                                match Permissions.decide PermissionMode.Default saved directory call with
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
                                        allow = { tool = s.tool; pattern = None } :: rules.allow }
                                    directory
                                    s

                            before <> Decision.Allow || after = Decision.Allow)
                    ) ] ]
