module Galatea.App.ClientGitTests

open System
open System.IO
open System.Threading
open Expecto
open Galatea.Tui

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-client-git-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }

let private git = Galatea.GitFixture.run

let private branch directory =
    task { return! (ClientGit.readBranch directory CancellationToken.None) }

let tests =
    testList
        "client Git"
        [
            testList
                "integration"
                [
                    testCaseTask "local branch handles unborn HEAD, linked worktree, and detached HEAD"
                    <| fun () ->
                        task {
                            do!
                                temporary (fun root ->
                                    task {
                                        let repository = Path.Combine(root, "repository")
                                        Directory.CreateDirectory repository |> ignore
                                        let! awaited2 = branch repository
                                        Expect.isNone (awaited2) "nonrepository omits branch"
                                        git repository [ "init"; "-q"; "-b"; "topic" ]
                                        let! awaited3 = branch repository
                                        Expect.equal (awaited3) (Some "topic") "unborn branch is named"
                                        File.WriteAllText(Path.Combine(repository, "file.txt"), "fixture")
                                        git repository [ "add"; "file.txt" ]

                                        git
                                            repository
                                            [
                                                "-c"
                                                "user.name=Fixture"
                                                "-c"
                                                "user.email=fixture@example.invalid"
                                                "commit"
                                                "-q"
                                                "-m"
                                                "fixture"
                                            ]

                                        let linked = Path.Combine(root, "linked worktree")
                                        git repository [ "worktree"; "add"; "-q"; "-b"; "linked"; linked ]
                                        let! awaited4 = branch linked

                                        Expect.equal
                                            (awaited4)
                                            (Some "linked")
                                            "linked worktree branch is read through Git"

                                        git repository [ "checkout"; "-q"; "--detach"; "HEAD" ]
                                        let! awaited5 = branch repository
                                        Expect.equal (awaited5) (Some "detached") "detached HEAD is identified"
                                        let! awaited6 = branch linked

                                        return
                                            Expect.equal
                                                (awaited6)
                                                (Some "linked")
                                                "other worktree keeps its own branch"
                                    })

                        }
                ]
        ]
