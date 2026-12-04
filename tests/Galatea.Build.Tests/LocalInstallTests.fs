module Galatea.Build.LocalInstallTests

open System
open System.IO
open Expecto

let private withDirectory action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-install-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        action (Path.Combine(directory, "share")) (Path.Combine(directory, "bin"))
    finally
        Directory.Delete(directory, true)

let private publish (version: string) staging =
    File.WriteAllText(Path.Combine(staging, "Galatea.App"), version)
    File.WriteAllText(Path.Combine(staging, "Galatea.App.dll"), version + " assembly")
    let assets = Path.Combine(staging, "runtimes", "linux-x64", "native")
    Directory.CreateDirectory assets |> ignore
    File.WriteAllText(Path.Combine(assets, "libe_sqlite3.so"), version + " library")

let private expectClean root bin =
    Expect.sequenceEqual
        (Directory.GetDirectories root |> Array.map Path.GetFileName)
        [| "app" |]
        "only the installed directory remains"

    Expect.sequenceEqual
        (Directory.GetFileSystemEntries bin |> Array.map Path.GetFileName)
        [| "galatea" |]
        "no temporary command link remains"

let tests =
    testList
        "unit.local install"
        [
            testCase "refuses blank and relative profiles" (fun () ->
                for profile in [ ""; " \t\r\n"; "."; "relative/profile" ] do
                    Expect.throwsT<ArgumentException>
                        (fun () -> LocalInstall.resolvePaths profile |> ignore)
                        "invalid profile is refused before resolving installation paths")
            testCase "resolves an absolute profile without creating directories" (fun () ->
                withDirectory (fun profile _ ->
                    let root, bin = LocalInstall.resolvePaths (Path.Combine(profile, "."))
                    Expect.equal root (Path.Combine(profile, ".local", "share", "galatea")) "absolute install root"
                    Expect.equal bin (Path.Combine(profile, ".local", "bin")) "absolute command directory"

                    Expect.isEmpty
                        (Directory.GetFileSystemEntries(Path.GetDirectoryName profile |> nonNull))
                        "no paths created"))
            testCase "refuses invalid install paths before filesystem changes or publishing" (fun () ->
                withDirectory (fun root bin ->
                    let directory = Path.GetDirectoryName root |> nonNull

                    let relative =
                        Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(directory, "relative"))

                    for path in [ ""; " \t\r\n"; relative ] do
                        for installRoot, installBin in [ path, bin; root, path ] do
                            let mutable published = false

                            Expect.throwsT<ArgumentException>
                                (fun () ->
                                    LocalInstall.install installRoot installBin (fun _ -> published <- true)
                                    |> ignore)
                                "invalid install path is refused"

                            Expect.isFalse published "publish was not called"

                            Expect.isEmpty
                                (Directory.GetFileSystemEntries directory)
                                "no directories or links created"))
            testCase "installs the complete publish directory and command link" (fun () ->
                withDirectory (fun root bin ->
                    let command = LocalInstall.install root bin (publish "first")
                    let app = Path.Combine(root, "app")
                    Expect.equal command (Path.Combine(bin, "galatea")) "installed command path"

                    Expect.equal
                        (FileInfo(command).LinkTarget)
                        (Path.Combine(app, "Galatea.App"))
                        "command points to the apphost"

                    Expect.equal (File.ReadAllText command) "first" "command resolves"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(app, "Galatea.App.dll")))
                        "first assembly"
                        "assembly name is preserved"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(app, "runtimes", "linux-x64", "native", "libe_sqlite3.so")))
                        "first library"
                        "nested runtime assets are preserved"

                    expectClean root bin))
            testCase "normalizes install paths and the absolute command link target" (fun () ->
                withDirectory (fun root bin ->
                    let command =
                        LocalInstall.install (Path.Combine(root, ".")) (Path.Combine(bin, ".")) (publish "first")

                    Expect.equal command (Path.Combine(bin, "galatea")) "command path is normalized"

                    Expect.equal
                        (FileInfo(command).LinkTarget)
                        (Path.Combine(root, "app", "Galatea.App"))
                        "link target is absolute and normalized"

                    Expect.equal (File.ReadAllText command) "first" "normalized command resolves"
                    expectClean root bin))
            testCase "replaces an existing install and symlink without rewriting old files" (fun () ->
                withDirectory (fun root bin ->
                    let command = LocalInstall.install root bin (publish "old")
                    let oldFile = Path.Combine(root, "app", "Galatea.App")

                    use old =
                        new FileStream(
                            oldFile,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite ||| FileShare.Delete
                        )

                    File.WriteAllText(Path.Combine(root, "app", "obsolete"), "old")
                    LocalInstall.install root bin (publish "new") |> ignore
                    use reader = new StreamReader(old)
                    Expect.equal (reader.ReadToEnd()) "old" "an existing reader retains the old inode"
                    Expect.equal (File.ReadAllText command) "new" "the existing command resolves to the replacement"
                    Expect.equal (FileInfo(command).LinkTarget) oldFile "the replacement is a symlink"
                    Expect.isFalse (File.Exists(Path.Combine(root, "app", "obsolete"))) "old-only files are removed"
                    expectClean root bin))
            testCase "replaces a dangling command symlink" (fun () ->
                withDirectory (fun root bin ->
                    Directory.CreateDirectory bin |> ignore
                    let command = Path.Combine(bin, "galatea")
                    File.CreateSymbolicLink(command, Path.Combine(root, "missing")) |> ignore
                    LocalInstall.install root bin (publish "new") |> ignore
                    Expect.equal (File.ReadAllText command) "new" "dangling link is replaced"
                    expectClean root bin))
            testCase "a publish failure leaves the installed app and command intact" (fun () ->
                withDirectory (fun root bin ->
                    let command = LocalInstall.install root bin (publish "old")

                    Expect.throwsT<IOException>
                        (fun () ->
                            LocalInstall.install root bin (fun staging ->
                                publish "partial" staging
                                raise (IOException "publish failed"))
                            |> ignore)
                        "publish error propagates"

                    Expect.equal (File.ReadAllText command) "old" "old installation remains available"
                    expectClean root bin))
            testCase "a missing apphost leaves the installed app and command intact" (fun () ->
                withDirectory (fun root bin ->
                    let command = LocalInstall.install root bin (publish "old")

                    Expect.throwsT<InvalidOperationException>
                        (fun () -> LocalInstall.install root bin ignore |> ignore)
                        "incomplete publish is refused"

                    Expect.equal (File.ReadAllText command) "old" "old installation remains available"
                    expectClean root bin))
            testCase "a command replacement failure restores the previous install" (fun () ->
                withDirectory (fun root bin ->
                    let command = LocalInstall.install root bin (publish "old")
                    File.Delete command
                    Directory.CreateDirectory command |> ignore

                    Expect.throwsT<IOException>
                        (fun () -> LocalInstall.install root bin (publish "new") |> ignore)
                        "command directory cannot be replaced by a link"

                    Expect.equal
                        (File.ReadAllText(Path.Combine(root, "app", "Galatea.App")))
                        "old"
                        "backup is restored"

                    Expect.isTrue (Directory.Exists command) "the conflicting directory is preserved"
                    expectClean root bin))
        ]
