module Galatea.Tests.MemoryTests

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Microsoft.Win32.SafeHandles
open Expecto
open Galatea.Engine
open Galatea.Tests.EngineFixture

[<DllImport("libc", ExactSpelling = true)>]
extern int private flock(SafeFileHandle descriptor, int operation)

let tests =
    testList
        "integration.memory"
        [
            test "memory is private, byte-bounded, hash-checked and replaced atomically" {
                use tmp = new TempDir()

                let read () =
                    Memory.read tmp.Root MemoryScope.User |> ok

                let update = Memory.update tmp.Root MemoryScope.User
                let empty = read ()
                Expect.isFalse empty.exists "new"
                Expect.equal empty.content "" "empty"
                let content = String.replicate 4096 "é"
                let first = update None content |> ok
                Expect.equal (read ()) first "8192 bytes"
                Expect.equal first.sha256 (bytes content |> SHA256.HashData |> Convert.ToHexStringLower) "SHA-256"
                let path = tmp.Path "memory/user.md"
                use old = File.OpenRead path
                Expect.equal (update (Some first.sha256) (content + "x")) (Error MemoryError.TooLarge) "8193 bytes"
                let second = update (Some first.sha256) "second" |> ok
                Expect.equal old.Length 8192L "old descriptor intact"
                Expect.equal (mode path) 0o600 "private"

                for expected in [ None; Some first.sha256 ] do
                    Expect.equal (update expected "stale") (Error(MemoryError.Conflict second)) "latest returned"

                File.WriteAllText(path, "external")
                let externalChange = read ()

                Expect.equal
                    (update (Some second.sha256) "bad")
                    (Error(MemoryError.Conflict externalChange))
                    "on-disk hash"

                Expect.equal (File.ReadAllText path) "external" "unchanged"
                Expect.equal (Directory.GetFiles(tmp.Path "memory")) [| path |] "only memory"
            }
            test "project isolation and invalid project paths" {
                use tmp = new TempDir()
                let scope = MemoryScope.Project "project-one"
                let before = Memory.read tmp.Root scope |> ok
                let after = Memory.update tmp.Root scope (Some before.sha256) "hello" |> ok
                Expect.equal (Memory.read tmp.Root scope) (Ok after) "round trip"
                Expect.equal (mode (tmp.Path "memory/projects/project-one.md")) 0o600 "mode"
                Expect.isFalse (Memory.read tmp.Root MemoryScope.User |> ok).exists "separate from user"
                Expect.isError (Memory.update tmp.Root (MemoryScope.Project "../user") None "bad") "no traversal"
            }
            test "main checkout, subdirectories and worktrees share a common directory key" {
                use tmp = new TempDir()
                let common = tmp.Dir "Main Repo/.git"
                let main = tmp.Path "Main Repo"
                let nested = tmp.Dir "Main Repo/sub/dir"
                let work = tmp.Dir "linked"
                tmp.Write "Main Repo/.git/worktrees/w/commondir" "../..\n" |> ignore
                tmp.Write "linked/.git" "gitdir: ../Main Repo/.git/worktrees/w\n" |> ignore
                let id = Memory.projectIdForWorkspace main
                Expect.isTrue (Regex.IsMatch(id, "^main-repo-[0-9a-f]{16}$")) "safe slug and hash"
                Expect.equal (Memory.projectIdForWorkspace work) id "relative gitdir"
                Expect.equal (Memory.projectIdForWorkspace nested) id "discovery"
                tmp.Write "linked/.git" ("gitdir: " + common + "\n") |> ignore
                Expect.equal (Memory.projectIdForWorkspace work) id "absolute gitdir"
            }
            test "non-Git paths are canonical and distinct even when slugs collide" {
                use tmp = new TempDir()
                let first = tmp.Dir "a/src"
                let second = tmp.Dir "b/src"
                let alias = tmp.Path "alias"
                Directory.CreateSymbolicLink(alias, first) |> ignore
                let key = Memory.projectIdForWorkspace first
                Expect.equal (Memory.projectIdForWorkspace alias) key "canonical path"
                Expect.notEqual (Memory.projectIdForWorkspace second) key "suffix"
                tmp.Write "a/src/.git" "malformed" |> ignore
                Expect.equal (Memory.projectIdForWorkspace first) key "malformed pointer fallback"
            }
            testCaseTask "updates wait for an independent directory lock and compare the hash after release"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let dir = tmp.Dir "memory"

                    let contend expected whileLocked =
                        task {
                            use folder = Workspace.openNoFollowUnderRoot dir "." |> ok
                            Expect.equal (flock (folder, 2 ||| 4)) 0 "exclusive nonblocking lock"

                            // The synchronous waiter can occupy the only thread-pool worker.
                            let release =
                                Task.Factory.StartNew(
                                    (fun () ->
                                        Thread.Sleep 75
                                        whileLocked ()
                                        folder.Dispose()),
                                    TaskCreationOptions.LongRunning
                                )

                            let result = Memory.update tmp.Root MemoryScope.User expected "mine"
                            let released = folder.IsClosed
                            do! release
                            Expect.isTrue released "waited for lock"
                            return result
                        }

                    let! created = contend None ignore
                    let baseline = ok created

                    let! stale =
                        contend (Some baseline.sha256) (fun () -> tmp.Write "memory/user.md" "external" |> ignore)

                    let current = Memory.read tmp.Root MemoryScope.User |> ok
                    Expect.equal current.content "external" "concurrent change preserved"
                    Expect.equal stale (Error(MemoryError.Conflict current)) "exact snapshot"
                }
            testCaseTask "simultaneous updates with one baseline produce one winner and one current snapshot"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let update = Memory.update tmp.Root MemoryScope.User
                    let baseline = update None "start" |> ok

                    let save value =
                        Task.Run(fun () -> update (Some baseline.sha256) value)

                    let! results = Task.WhenAll [| save "a"; save "b" |]
                    let latest = Memory.read tmp.Root MemoryScope.User |> ok
                    Expect.equal (results |> Array.filter Result.isOk) [| Ok latest |] "single writer"

                    Expect.equal
                        (results |> Array.filter Result.isError)
                        [| Error(MemoryError.Conflict latest) |]
                        "loser"
                }
        ]
