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
        let! separators = Gen.listOfLength 2 (Gen.elements [ " "; " && "; " | "; "; "; " || " ])
        return String.concat "" [ words[0]; separators[0]; words[1]; separators[1]; words[2] ]
    }
    |> Arb.fromGen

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

                    Expect.equal (decide PermissionMode.Default (edit "/work/a.fs")) Decision.Ask "edit in Default"
                    Expect.equal (decide PermissionMode.AcceptEdits (edit "/work/a.fs")) Decision.Allow "AcceptEdits"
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
                        (Permissions.suggest (edit "/work/src/a.fs")
                         |> Option.map (List.map Permissions.format))
                        (Some [ "edit(//work/src/a.fs)" ])
                        "an absolute path rule"

                    Expect.equal
                        (Permissions.suggest (subject "mcp__x__y" ToolKind.External Target.Nothing)
                         |> Option.map (List.map Permissions.format))
                        (Some [ "mcp__x__y" ])
                        "the whole tool"

                    Expect.isNone (Permissions.suggest (shell "rm *.log")) "a wildcard is never saved"

                    let saved =
                        { Permissions.empty with
                            allow = (Permissions.suggest (edit "/work/src/a.fs")).Value }

                    Expect.equal
                        (Permissions.decide PermissionMode.Default saved directory (edit "/work/src/a.fs"))
                        Decision.Allow
                        "the saved path is allowed"

                    Expect.equal
                        (Permissions.decide PermissionMode.Default saved directory (edit "/work/src/b.fs"))
                        Decision.Ask
                        "another path still asks" ]
          testList
              "properties/unit"
              [ testCase "deny rules decide in every mode"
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
