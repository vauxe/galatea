module Galatea.App.ClientGitTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open Expecto
open Galatea.Tui

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-client-git-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private git directory arguments =
    let start =
        ProcessStartInfo("git", UseShellExecute = false, WorkingDirectory = directory)

    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for argument in arguments do
        start.ArgumentList.Add argument

    use child = new Process(StartInfo = start)
    Expect.isTrue (child.Start()) "Git fixture starts"
    let output = child.StandardOutput.ReadToEndAsync()
    let error = child.StandardError.ReadToEndAsync()

    if not (child.WaitForExit 5000) then
        child.Kill(true)
        failtest "Git fixture timed out"

    Expect.equal child.ExitCode 0 ("Git fixture succeeds: " + error.Result + output.Result)

let private branch directory =
    ClientGit.readBranch directory CancellationToken.None
    |> fun task -> task.GetAwaiter().GetResult()

let tests =
    testList
        "client Git"
        [ testList
              "integration"
              [ testCase "local branch handles unborn HEAD, linked worktree, and detached HEAD"
                <| fun () ->
                    temporary (fun root ->
                        let repository = Path.Combine(root, "repository")
                        Directory.CreateDirectory repository |> ignore
                        Expect.isNone (branch repository) "nonrepository omits branch"

                        git repository [ "init"; "-q"; "-b"; "topic" ]
                        Expect.equal (branch repository) (Some "topic") "unborn branch is named"

                        File.WriteAllText(Path.Combine(repository, "file.txt"), "fixture")
                        git repository [ "add"; "file.txt" ]

                        git
                            repository
                            [ "-c"
                              "user.name=Fixture"
                              "-c"
                              "user.email=fixture@example.invalid"
                              "commit"
                              "-q"
                              "-m"
                              "fixture" ]

                        let linked = Path.Combine(root, "linked worktree")
                        git repository [ "worktree"; "add"; "-q"; "-b"; "linked"; linked ]
                        Expect.equal (branch linked) (Some "linked") "linked worktree branch is read through Git"

                        git repository [ "checkout"; "-q"; "--detach"; "HEAD" ]

                        Expect.equal (branch repository) (Some "detached") "detached HEAD is identified"
                        Expect.equal (branch linked) (Some "linked") "other worktree keeps its own branch") ] ]
