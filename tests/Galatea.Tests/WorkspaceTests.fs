module Galatea.Tests.WorkspaceTests

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Engine
open Galatea.Tests.EngineFixture

let private change oldText newText =
    { oldText = oldText; newText = newText }

let private png = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]

let private paths =
    testList
        "integration.paths"
        [
            testCaseTask "only ancestors above the existing root may be symlinks"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = tmp.Dir "private/var/repo"
                    Directory.CreateSymbolicLink(tmp.Path "var", tmp.Path "private/var") |> ignore
                    let alias = tmp.Path "var/repo///"
                    let tracker = ModifiedTracker()

                    let create dir =
                        Workspace.editAsync dir tracker (EditRequest.Create("sub/x", "hello")) CancellationToken.None

                    let! created = create alias
                    Expect.isOk created "alias"
                    Expect.equal (Workspace.readText alias "sub/x" None None 50 |> ok).text "1: hello\n" "OS alias"
                    Expect.equal (File.ReadAllText(tmp.Path "private/var/repo/sub/x")) "hello" "physical path"
                    Directory.CreateSymbolicLink(tmp.Path "var/link", root) |> ignore
                    Expect.isError (Workspace.listDir (tmp.Path "var/link///") "." 1) "root link with slashes"
                    let! missing = create (tmp.Path "var/missing/repo")
                    Expect.isError missing "missing anchor"
                    Expect.isFalse (Directory.Exists(tmp.Path "var/missing")) "no ancestors created"
                }
            testCaseTask "no-follow rejects leaf and parent links for every operation"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = tmp.Dir "root"
                    let files = tmp.Dir "files"
                    let outside = tmp.Write "outside/target" "secret"
                    let image = tmp.Path "outside/image"
                    File.WriteAllBytes(image, png)
                    tmp.Dir "root/docs" |> ignore

                    Directory.CreateSymbolicLink(tmp.Path "root/docs/link", tmp.Path "outside")
                    |> ignore

                    File.CreateSymbolicLink(tmp.Path "root/file", outside) |> ignore
                    File.CreateSymbolicLink(tmp.Path "root/image", image) |> ignore
                    let tracker = ModifiedTracker()

                    let edit request =
                        Workspace.editAsync root tracker request CancellationToken.None

                    for path in
                        [
                            "docs/link/target"
                            "file"
                            "../outside/target"
                            outside
                            "docs/link/../target"
                            "file\000x"
                        ] do
                        Expect.isError (Workspace.openNoFollowUnderRoot root path) path
                        Expect.isError (Workspace.resolveNoFollowUnderRoot root path) path
                        Expect.isError (Workspace.readText root path None None 100) path
                        Expect.isError (Workspace.searchFiles root path "secret" 1 None None) path
                        let! result = edit (EditRequest.Create(path, "created"))
                        Expect.isError result path
                        let! result = edit (EditRequest.Replace(path, [ change "secret" "edited" ]))
                        Expect.isError result path
                        let! result = edit (EditRequest.Delete path)
                        Expect.isError result path

                    let! result = edit (EditRequest.Create("docs/link/new/inside", "bad"))
                    Expect.isError result "no mkdir through link"
                    Expect.isFalse (Directory.Exists(tmp.Path "outside/new")) "no outside directories"
                    Expect.isError (Workspace.listDir root "docs/link" 10) "cannot enumerate"

                    Expect.isError
                        (Workspace.searchFiles root "docs/link" "secret" 10 None None)
                        "scope cannot be a link"

                    Expect.isEmpty
                        (Workspace.searchFiles root "." "secret" 10 None None |> ok).matches
                        "recursive search skips links"

                    for path in [ "image"; "docs/link/image" ] do
                        Expect.isError (Workspace.readImage root path files 8) path

                    Expect.isEmpty (Directory.GetFiles files) "no copied objects"
                    Expect.isEmpty (tracker.Snapshot()) "no modifications"
                    Expect.isTrue (File.Exists(tmp.Path "root/file")) "link still there"
                    Expect.equal (File.ReadAllText outside) "secret" "outside untouched"
                }
            test "held descriptors survive replacement and fresh opens recheck the anchor" {
                use tmp = new TempDir()
                let root = tmp.Dir "root"
                tmp.Write "root/sub/x" "before" |> ignore
                tmp.Write "external/x" "after" |> ignore
                use handle = Workspace.openNoFollowUnderRoot root "sub/x" |> ok
                Directory.Move(tmp.Path "root/sub", tmp.Path "old")
                Directory.CreateSymbolicLink(tmp.Path "root/sub", tmp.Path "external") |> ignore
                use file = new FileStream(handle, FileAccess.Read)
                let data = Array.zeroCreate<byte> 6
                file.ReadExactly data
                Expect.equal data "before"B "original file"
                Expect.isError (Workspace.resolveNoFollowUnderRoot root "sub/x") "fresh check"
                Expect.isError (Workspace.listDir (tmp.Path "root/sub") "." 5) "anchor itself is a symlink"
            }
        ]

let private reads =
    testList
        "integration.read"
        [
            test "bounded directory listing and numbered UTF-8 ranges with byte-safe truncation" {
                use tmp = new TempDir()
                tmp.Dir "docs" |> ignore
                tmp.Write "a" "\uFEFFone\r\n汉字💬\r\nlast" |> ignore
                let full = Workspace.listDir tmp.Root "." 2 |> ok
                Expect.equal (full.entries, full.truncated) ([ "a"; "docs/" ], false) "exactly at limit"
                let partial = Workspace.listDir tmp.Root "" 1 |> ok
                Expect.equal (partial.entries.Length, partial.truncated) (1, true) "more entries"
                let read = Workspace.readText tmp.Root "a"
                Expect.equal (read None (Some 2) 100 |> ok).text "1: one\n2: 汉字💬\n" "BOM CRLF"
                Expect.equal (read (Some 2) (Some 2) 10) (Ok { text = "2: 汉字"; truncated = true }) "no split rune"

                Expect.equal
                    (read (Some 2) None 100)
                    (Ok
                        {
                            text = "2: 汉字💬\n3: last\n"
                            truncated = false
                        })
                    "to EOF"

                for n in 1..35 do
                    let result = read None None n |> ok
                    Expect.isLessThanOrEqual (bytes result.text).Length n "byte cap"

                Expect.isError (read (Some 3) (Some 2) 10) "descending range"
                Expect.isError (read (Some 0) None 10) "one-based"
                Expect.isError (Workspace.readText tmp.Root "docs" None None 10) "not regular"
            }
            test "text ranges cross buffer boundaries without splitting UTF-8" {
                use tmp = new TempDir()
                let longLine = String.replicate 65536 "z"
                tmp.Write "big" (longLine + "\r\n💡\nend") |> ignore
                let read = Workspace.readText tmp.Root "big"
                Expect.equal (read None None 5) (Ok { text = "1: zz"; truncated = true }) "long first line"

                Expect.equal
                    (read (Some 2) (Some 2) 8)
                    (Ok { text = "2: 💡\n"; truncated = false })
                    "skip and read exactly"

                Expect.equal (read (Some 4) None 20) (Ok { text = ""; truncated = false }) "past end"
            }
            test "search skips binary and Git metadata, limits matches and line length, rejects backtracking constructs" {
                use tmp = new TempDir()
                tmp.Write "a/.git/private" "needle" |> ignore

                tmp.Write "a/sub/notes" ("other\nneedle" + String.replicate 10000 "!" + "\nneedle")
                |> ignore

                tmp.Write "a/binary" "needle\n\000" |> ignore
                File.WriteAllBytes(tmp.Path "a/bad", [| 255uy |])

                let search pattern limit =
                    Workspace.searchFiles tmp.Root "a" pattern limit None None
                    |> Result.map _.matches

                let hits = search "^nee[a-z]+" 8 |> ok

                Expect.equal
                    (hits |> List.map (fun h -> h.path, h.line))
                    [ "a/sub/notes", 2; "a/sub/notes", 3 ]
                    "filtered"

                Expect.equal hits.Head.text.Length 512 "bounded preview"
                Expect.equal (search "needle" 1 |> ok |> List.length) 1 "cap"
                Expect.isError (search "(?=needle)" 1) "unsupported"
                Expect.isError (search "[" 1) "invalid"

                for path in [ "a/binary"; "a/bad" ] do
                    Expect.isError (Workspace.readText tmp.Root path None None 3) path
            }
            test "search filters the scope, entire subdirectories and individual files before opening" {
                use tmp = new TempDir()
                let hidden = tmp.Write "private/sub/data" "needle"
                let log = tmp.Write "audit" "needle"
                tmp.Write "public/data" "needle" |> ignore
                let visited = ResizeArray<string>()

                let allow path =
                    visited.Add path
                    path <> tmp.Path "private" && path <> log

                let search path =
                    Workspace.searchFiles (tmp.Root + "///") path "needle" 10 (Some allow) None
                    |> Result.map _.matches

                Expect.equal (search "." |> ok |> List.map _.path) [ "public/data" ] "single visible hit"
                Expect.equal visited[0] tmp.Root "scope has no trailing separator"
                Expect.isFalse (visited.Contains hidden) "subtree pruned"
                Expect.isError (search "private") "scope itself refused"

                let refuseRoot path =
                    Expect.equal path "/" "root keeps its slash"
                    false

                Expect.isError (Workspace.searchFiles "/" "." "needle" 1 (Some refuseRoot) None) "root refused"
            }
            test "search continues past unreadable files and directories and oversized files" {
                use tmp = new TempDir()
                let file = tmp.Write "blocked" "inaccessible"
                let folder = tmp.Dir "closed"
                tmp.Write "closed/file" "inaccessible" |> ignore
                tmp.Write "visible" "needle" |> ignore
                tmp.Write "large" ("needle\n" + String('a', 2097152)) |> ignore

                try
                    File.SetUnixFileMode(file, UnixFileMode.None)
                    File.SetUnixFileMode(folder, UnixFileMode.None)

                    let hits =
                        Workspace.searchFiles tmp.Root "." "needle" 10 None None |> ok |> _.matches

                    Expect.equal (hits |> List.map _.path) [ "visible" ] "readable match survives"
                finally
                    File.SetUnixFileMode(folder, enum<UnixFileMode> 0o700)
                    File.SetUnixFileMode(file, enum<UnixFileMode> 0o600)
            }
            test "indexed search refuses escapes, links, protected ancestors and stale names" {
                use tmp = new TempDir()
                let outside = tmp.Write "sibling" "needle"
                tmp.Write "scope/visible" "needle" |> ignore
                tmp.Write "scope/hidden/data" "needle" |> ignore
                tmp.Write "scope/.git/config" "needle" |> ignore
                File.CreateSymbolicLink(tmp.Path "scope/link", outside) |> ignore
                Directory.CreateSymbolicLink(tmp.Path "scope/alias", tmp.Root) |> ignore
                let allow path = path <> tmp.Path "scope/hidden"

                let candidates =
                    [
                        "scope/vanished"
                        "sibling"
                        "scope/../sibling"
                        outside
                        "scope/alias/sibling"
                        "scope/link"
                        "scope/.git/config"
                        "scope/hidden/data"
                        "scope/visible"
                    ]

                let r =
                    Workspace.searchFiles tmp.Root "scope" "needle" 1 (Some allow) (Some candidates)
                    |> ok

                Expect.equal (r.matches |> List.map _.path) [ "scope/visible" ] "safe candidate"
                Expect.equal (r.truncated, r.scannedFiles) (false, 1) "exactly one result at EOF"
                Expect.isError (Workspace.searchFiles tmp.Root "scope/.git" "needle" 1 None (Some [])) "git scope"
            }
            test "clipping the only matching line marks a search incomplete even at EOF" {
                use tmp = new TempDir()

                for length in [ 512; 513 ] do
                    tmp.Write "one" (String('x', length - 1) + "!") |> ignore

                    for paths in [ None; Some [ "one" ] ] do
                        let r = Workspace.searchFiles tmp.Root "." "!" 1 None paths |> ok
                        Expect.equal r.matches.Head.text.Length 512 "preview length"
                        Expect.equal r.truncated (length > 512) "clipped match past preview"
            }
            test "file, byte, match and depth limits report incomplete searches" {
                use tmp = new TempDir()
                let file = tmp.Write "match" "needle\nneedle\n"

                for paths in [ None; Some [ "match" ] ] do
                    let r = Workspace.searchFiles tmp.Root "." "needle" 1 None paths |> ok
                    Expect.equal (r.matches.Length, r.truncated) (1, true) "another line"

                let scan files =
                    Workspace.searchFiles tmp.Root "." "absent" 10 None (Some files) |> ok

                File.WriteAllText(file, "")
                let cap = scan (List.replicate 10001 "match")
                Expect.equal (cap.scannedFiles, cap.truncated) (10000, true) "file cap"
                File.WriteAllBytes(file, Array.zeroCreate 2097152)
                let budget = scan (List.replicate 33 "match")
                Expect.equal (budget.scannedFiles, budget.truncated) (32, true) "64 MiB"
                tmp.Write (String.replicate 65 "d/" + "item") "needle" |> ignore
                let deep = Workspace.searchFiles tmp.Root "." "needle" 100 None None |> ok
                Expect.isTrue deep.truncated "omitted subtree"
            }
            test "directories do not consume the regular file limit" {
                use tmp = new TempDir()

                for i in 1..10001 do
                    tmp.Dir $"dir{i}" |> ignore

                tmp.Write "visible" "needle" |> ignore
                let result = Workspace.searchFiles tmp.Root "." "needle" 2 None None |> ok

                Expect.equal
                    (result.scannedFiles, result.matches.Length, result.truncated)
                    (1, 1, false)
                    "complete walk"
            }
            test "spill reads reject traversal, symlinks and directory components" {
                use tmp = new TempDir()
                let dir = tmp.Dir "files"
                let file = tmp.Write "files/log" "first\nlast"
                File.CreateSymbolicLink(tmp.Path "files/sym", file) |> ignore

                let read name =
                    Workspace.readSpillOutput dir name (Some 2) None 32

                Expect.equal (read "log" |> ok).text "2: last\n" "sliced"

                for name in [ ""; "."; ".."; "sym"; "../files/log"; "./log"; file; "sub\\log" ] do
                    Expect.isError (read name) name
            }
            test "images use magic and limits, private immutable copies and a no-follow destination" {
                use tmp = new TempDir()
                let files = tmp.Path "files"

                for signature, mime in
                    [
                        png, "image/png"
                        [| 255uy; 216uy; 255uy |], "image/jpeg"
                        "RIFF1234WEBP"B, "image/webp"
                        "GIF89a"B, "image/gif"
                        "GIF87a"B, "image/gif"
                    ] do
                    File.WriteAllBytes(tmp.Path "pic", signature)
                    let image = Workspace.readImage tmp.Root "pic" files signature.Length |> ok
                    Expect.equal (mode files) 0o700 "private image directory"
                    Expect.equal (image.mimeType, image.bytes) (mime, int64 signature.Length) "metadata"
                    let path = Path.Combine(files, image.fileId)
                    Expect.equal (mode path, File.ReadAllBytes path) (0o600, signature) "contents"
                    Expect.isError (Workspace.readImage tmp.Root "pic" files (signature.Length - 1)) "too large"

                let outside = tmp.Dir "outside"
                File.SetUnixFileMode(outside, enum<UnixFileMode> 0o755)
                Directory.CreateSymbolicLink(tmp.Path "dest", outside) |> ignore

                for path in [ "dest"; "dest///" ] do
                    Expect.isError (Workspace.readImage tmp.Root "pic" (tmp.Path path) 1024) "linked destination"

                Expect.equal (mode outside) 0o755 "no chmod through destination symlink"
                tmp.Write "bad.png" "RIFF1234junk" |> ignore
                Expect.isError (Workspace.readImage tmp.Root "bad.png" files 1024) "magic"
                Expect.equal (Directory.GetFiles(files).Length) 5 "no partial files"
            }
        ]

let private edits =
    testList
        "integration.edit"
        [
            testCaseTask "dot edits queue on the workspace itself even at the filesystem root"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    for root in [ "/"; tmp.Root ] do
                        let release =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let held = DirectoryWrites.run root CancellationToken.None (fun () -> release.Task)

                        let attempt =
                            Workspace.editAsync
                                root
                                (ModifiedTracker())
                                (EditRequest.Create(".", ""))
                                CancellationToken.None

                        try
                            Expect.isFalse attempt.IsCompleted "queued on root"
                        finally
                            release.SetResult()

                        do! held
                        let! result = attempt
                        Expect.isError result "cannot create over the root directory"
                }
            testCaseTask "invalid creates leave no directories and valid creates respect the umask"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let edit request =
                        Workspace.editAsync tmp.Root (ModifiedTracker()) request CancellationToken.None

                    for text in [ "bad\000"; String('é', 4194305) ] do
                        let! result = edit (EditRequest.Create("new/dir/file", text))
                        Expect.isError result "invalid content"
                        Expect.isFalse (Directory.Exists(tmp.Path "new")) "no partial path"

                    let reference = tmp.Write "normal/file" ""
                    let! result = edit (EditRequest.Create("new/dir/file", "hello"))
                    Expect.isOk result "applied"
                    Expect.equal (mode (tmp.Path "new/dir")) (mode (tmp.Path "normal")) "directory permissions"
                    Expect.equal (mode (tmp.Path "new/dir/file")) (mode reference) "file permissions"
                }
            testCaseTask "LF spans match CRLF lines with physical offsets and prefer verbatim matches"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let path = tmp.Write "x" "a\r\nb\r\nc\r\nd\r\n"

                    let edit request =
                        Workspace.editAsync tmp.Root (ModifiedTracker()) request CancellationToken.None

                    let! result =
                        edit (EditRequest.Replace("x", [ change "a\nb\n" "A\n"; change "d" "D" ]))

                    Expect.isOk result "applied"

                    Expect.equal (File.ReadAllText path) "A\r\nc\r\nD\r\n" "normalized match and replacement"
                    File.WriteAllText(path, "a\r\nb\r\na\nb\n")
                    let! result = edit (EditRequest.Replace("x", [ change "a\nb\n" "X\n" ]))
                    Expect.isOk result "applied"
                    Expect.equal (File.ReadAllText path) "a\r\nb\r\nX\r\n" "verbatim first"
                }
            testCaseTask "deleting a full line excludes the next untouched line from the hunk"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let path = tmp.Write "x" "a\nb\nc\n"

                    let edit request =
                        Workspace.editAsync tmp.Root (ModifiedTracker()) request CancellationToken.None

                    let! result = edit (EditRequest.Replace("x", [ change "b\n" "" ]))
                    let diff = ok result
                    Expect.equal diff "--- a/x\n+++ b/x\n@@ -2,1 +1,0 @@\n-b\n" "only b"
                    Expect.equal (File.ReadAllText path) "a\nc\n" "remaining lines"
                }
            testCaseTask "create, replace and delete produce diffs and record canonical paths once"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let tracker = ModifiedTracker()

                    let edit request =
                        Workspace.editAsync tmp.Root tracker request CancellationToken.None

                    let path = "a/b/c"
                    let! result = edit (EditRequest.Create(path, "a\nb\nc\n"))
                    let created = ok result
                    Expect.stringContains created "--- /dev/null\n+++ b/a/b/c\n@@ -0,0 +1,3 @@" "new file"
                    let! result = edit (EditRequest.Create(path, "lost"))
                    Expect.isError result "exclusive"
                    let! result = edit (EditRequest.Replace("a/./b//c", [ change "b" "B" ]))
                    let diff = ok result
                    Expect.equal diff "--- a/a/b/c\n+++ b/a/b/c\n@@ -2,1 +2,1 @@\n-b\n+B\n" "compact"
                    Expect.equal (File.ReadAllText(tmp.Path path)) "a\nB\nc\n" "applied"
                    let! result = edit (EditRequest.Delete path)
                    let deleted = ok result
                    Expect.stringContains deleted "+++ /dev/null" "deleted"
                    Expect.isFalse (File.Exists(tmp.Path path)) "gone"
                    Expect.equal (tracker.Snapshot()) [ tmp.Path path ] "one path"
                }
            testCaseTask "simultaneous edits use original offsets and preserve BOM, CRLF and executable permissions"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let path = tmp.Write "script" "\uFEFFone\r\ntwo\r\nthree\r\n"
                    File.SetUnixFileMode(path, enum<UnixFileMode> 0o751)

                    let edit request =
                        Workspace.editAsync tmp.Root (ModifiedTracker()) request CancellationToken.None

                    let! result =
                        edit (EditRequest.Replace("script", [ change "three" "one"; change "one" "three\nfour" ]))

                    Expect.isOk result "applied"

                    Expect.equal (File.ReadAllBytes path) (bytes "\uFEFFthree\r\nfour\r\ntwo\r\none\r\n") "preserved"
                    Expect.equal (mode path) 0o751 "permissions"
                    Expect.equal (Directory.GetFiles tmp.Root) [| path |] "no temporary files"
                }
            testCaseTask "distant edits emit separate hunks at shifted line numbers"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let gap = String.replicate 2000 "untouched\n"
                    tmp.Write "file" ("start\n" + gap + "finish") |> ignore

                    let request =
                        EditRequest.Replace("file", [ change "start" "a\nb"; change "finish" "done" ])

                    let! result =
                        Workspace.editAsync tmp.Root (ModifiedTracker()) request CancellationToken.None

                    let diff = ok result
                    Expect.stringContains diff "@@ -1,1 +1,2 @@" "start"
                    Expect.stringContains diff "@@ -2002,1 +2003,1 @@" "second edit"
                    Expect.stringContains diff "+done\n\\ No newline at end of file" "unterminated last line"
                    Expect.isLessThan diff.Length 200 "no intervening lines"
                }
            testCaseTask "ambiguous, missing, empty, duplicate and overlapping spans leave the original intact"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let path = tmp.Write "x" "abcd aaa"
                    let tracker = ModifiedTracker()

                    let edit request =
                        Workspace.editAsync tmp.Root tracker request CancellationToken.None

                    for olds in
                        [
                            []
                            [ "ab"; "bc" ]
                            [ "aa" ]
                            [ "a" ]
                            [ "missing" ]
                            [ "ab"; "ab" ]
                            [ "" ]
                            [ "ab"; "not here" ]
                        ] do
                        let spans = olds |> List.map (fun old -> change old "X")
                        let! result = edit (EditRequest.Replace("x", spans))
                        Expect.isError result "invalid batch"

                    Expect.equal (File.ReadAllText path) "abcd aaa" "no partial edits"
                    Expect.isEmpty (tracker.Snapshot()) "not recorded"

                    let! result = edit (EditRequest.Replace("x", [ change "ab" "cd"; change "cd" "ab" ]))
                    Expect.isOk result "applied"

                    Expect.equal (File.ReadAllText path) "cdab aaa" "adjacent swaps"
                }
            testCaseTask "parent flock protects replacement from same-inode writes and mode changes"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let tracker = ModifiedTracker()
                    let path = tmp.Write "file" "before"

                    for changeMode in [ false; true ] do
                        File.WriteAllText(path, "before")
                        File.SetUnixFileMode(path, enum<UnixFileMode> 0o600)
                        let original = Galatea.UnixFileStatus.entry path

                        let! pending =
                            task {
                                use lease =
                                    new Galatea.UnixFileStatus.LockLease(
                                        Workspace.openNoFollowUnderRoot tmp.Root "." |> ok
                                    )

                                Expect.isTrue (Galatea.UnixFileStatus.tryExclusiveLock lease) "hold parent"
                                let req = EditRequest.Replace("file", [ change "before" "edited" ])
                                let pending = Workspace.editAsync tmp.Root tracker req CancellationToken.None

                                do!
                                    Galatea.TestSupport.waitUntil
                                        (TimeSpan.FromSeconds 1.)
                                        (fun _ -> Task.FromResult(Directory.GetFiles(tmp.Root).Length = 2))
                                        "replacement staged after snapshot"

                                if changeMode then
                                    File.SetUnixFileMode(path, enum<UnixFileMode> 0o640)
                                else
                                    File.WriteAllText(path, "writer")

                                return pending
                            }

                        let! outcome = pending.WaitAsync Fixtures.timeout
                        Expect.equal outcome (Error "File changed during edit.") "conflict"
                        Expect.equal (Galatea.UnixFileStatus.entry path) original "inode intact"

                        Expect.equal
                            (File.ReadAllText path)
                            (if changeMode then "before" else "writer")
                            "no lost content"

                        Expect.equal (mode path) (if changeMode then 0o640 else 0o600) "no lost mode"
                        Expect.equal (Directory.GetFiles tmp.Root) [| path |] "no temporary files"

                    Expect.isEmpty (tracker.Snapshot()) "conflicts not recorded"
                }
            testCaseTask "cancelling directory queue and flock waiters releases the staged file and all permits"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let tracker = ModifiedTracker()
                    let path = tmp.Write "d/file" "before"
                    let dir = tmp.Path "d"

                    let update =
                        Workspace.editAsync
                            tmp.Root
                            tracker
                            (EditRequest.Replace("d/file", [ change "before" "after" ]))

                    use lease =
                        new Galatea.UnixFileStatus.LockLease(Workspace.openNoFollowUnderRoot dir "." |> ok)

                    Expect.isTrue (Galatea.UnixFileStatus.tryExclusiveLock lease) "external writer"
                    use stop = new CancellationTokenSource()
                    let blocked = update stop.Token
                    let queued = Array.init 128 (fun _ -> update stop.Token)
                    Expect.isFalse blocked.IsCompleted "flock wait returned"
                    Expect.isTrue (queued |> Array.forall (fun work -> not work.IsCompleted)) "queued"
                    Expect.equal (Directory.GetFiles dir).Length 2 "only the head stages a file"

                    let! other =
                        Workspace.editAsync
                            tmp.Root
                            tracker
                            (EditRequest.Create("other/file", "ok"))
                            CancellationToken.None

                    Expect.isOk other "different directory"
                    stop.Cancel()

                    do!
                        Galatea.TestSupport.throwsTask<OperationCanceledException>
                            (fun () -> task { let! _ = Task.WhenAll(Array.append queued [| blocked |]) in return () })
                            "all cancelled"

                    Expect.equal (Directory.GetFiles dir) [| path |] "staging removed"
                    Expect.equal (File.ReadAllText path) "before" "cancelled before commit"
                    (lease :> IDisposable).Dispose()
                    let! retry = update CancellationToken.None
                    Expect.isOk retry "retry"
                }

            testCaseTask "delete times out on the parent lease and never creates a lock file"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let path = tmp.Write "file" "keep"

                    let edit request =
                        Workspace.editAsync tmp.Root (ModifiedTracker()) request CancellationToken.None

                    do!
                        task {
                            use lease =
                                new Galatea.UnixFileStatus.LockLease(Workspace.openNoFollowUnderRoot tmp.Root "." |> ok)

                            Expect.isTrue (Galatea.UnixFileStatus.tryExclusiveLock lease) "hold parent"

                            let! blocked = edit (EditRequest.Delete "file")
                            Expect.equal blocked (Error "Edit conflict: parent directory is busy.") "bounded wait"

                            Expect.equal (Directory.GetFiles tmp.Root) [| path |] "original only"
                            Expect.equal (File.ReadAllText path) "keep" "deletion refused"
                            let! result = edit (EditRequest.Create("new", "ok"))
                            Expect.isOk result "no-clobber create needs no lease"
                        }

                    let! result = edit (EditRequest.Delete "file")
                    Expect.isOk result "released"
                }
            testCaseTask "concurrent edits through path aliases preserve every disjoint change"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let tokens = [| for i in 1..24 -> $"[{i}]" |]
                    let path = tmp.Write "d/file" (String.concat " " tokens)
                    let tracker = ModifiedTracker()

                    let update i text =
                        let rel = if i % 2 = 0 then "./d/file" else "d//./file"

                        Workspace.editAsync
                            tmp.Root
                            tracker
                            (EditRequest.Replace(rel, [ change text "ok" ]))
                            CancellationToken.None

                    let pending =
                        use lease =
                            new Galatea.UnixFileStatus.LockLease(
                                Workspace.openNoFollowUnderRoot (tmp.Path "d") "." |> ok
                            )

                        Expect.isTrue (Galatea.UnixFileStatus.tryExclusiveLock lease) "delay first edit"
                        let writes = tokens |> Array.mapi update
                        Expect.isTrue (writes |> Array.forall (fun work -> not work.IsCompleted)) "all pending"
                        writes

                    let! results = Task.WhenAll pending

                    for result in results do
                        ok result |> ignore

                    Expect.equal
                        (File.ReadAllText path)
                        (Array.create tokens.Length "ok" |> String.concat " ")
                        "all changes"

                    Expect.equal (tracker.Snapshot()) [ path ] "shared tracker"
                }
        ]

let tests = testList "workspace" [ paths; reads; edits ]
