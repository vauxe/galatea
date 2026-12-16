module Galatea.Tests.JournalTests

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Engine
open Galatea.TestSupport
open Galatea.Tests.EngineFixture
open Galatea.Tests.Fixtures

let private meta id =
    {
        id = id
        role = SessionRole.Root
        parentId = None
        childName = None
        template = None
        readOnly = false
        title = "new\nsession"
        cwd = "/repo"
        addDirs = [ "/tmp", true; "/here", false ]
        model = "main"
        autonomy = Autonomy.Ask
        worktree = None
        createdAt = DateTimeOffset.UnixEpoch
        updatedAt = DateTimeOffset.UtcNow
    }

let private note id value =
    {
        id = id
        name = "note"
        args = sprintf """{"content":"%s"}""" value
    }

let private failed id =
    Event.ToolResult
        {
            callId = id
            output = { output "oops" with isError = true }
        }

let private noteTests =
    testList
        "unit.journal"
        [
            test "selects the latest successful call in call order, even with reused ids" {
                let events =
                    [
                        model (calls [ note "id" "one"; note "b" "two" ])
                        reply "b"
                        reply "id"
                        model (calls [ note "id" "bad" ])
                        failed "id"
                        model (calls [ call "note" "a" ])
                        reply "a"
                        model (calls [ note "b" "pending" ])
                    ]

                Expect.equal (Journal.latestNote (entries events)) (Some "two") "paired per model turn"
            }
            test "rewinds drop notes and compaction uses uptoSeq rather than log position" {
                let history =
                    [
                        model (calls [ note "a" "old" ])
                        reply "a"
                        model (calls [ note "b" "keep" ])
                        reply "b"
                        Event.Compaction(2L, "summary", None)
                        model (calls [ note "c" "discard" ])
                        reply "c"
                        Event.Rewind 5L
                    ]

                Expect.equal (Journal.latestNote (entries history)) (Some "keep") "still visible"

                Expect.isNone
                    (Journal.latestNote (entries (history @ [ Event.Compaction(4L, "later", None) ])))
                    "covered"
            }
        ]

let private writeAll (writer: SessionWriter) events =
    task {
        for event in events do
            let! _ = writer.Append event
            ()
    }

let private withTail (tail: byte[]) =
    task {
        use tmp = new TempDir()

        let openWriter () =
            SessionWriter.OpenExisting(tmp.Root, "r") |> ok |> fst

        let! dir =
            task {
                use writer = SessionWriter.Create(tmp.Root, meta "r") |> ok
                let! _ = writer.Append(input "hello")
                return writer.SessionDir
            }

        let file = Path.Combine(dir, "history.jsonl")
        let original = File.ReadAllBytes file
        File.AppendAllBytes(file, tail)
        Expect.equal (Journal.readEntries dir) (Ok(entries [ input "hello" ])) "reader ignores suffix"
        Expect.equal (File.ReadAllBytes file) (Array.append original tail) "reader left bytes intact"

        let! next =
            task {
                use writer = openWriter ()
                Expect.equal (File.ReadAllBytes file) original "writer recovered"
                return! writer.Append answer
            }

        Expect.equal next.seq 2L "continued"
        use _again = openWriter ()
        Expect.equal (Journal.readEntries dir) (Ok(entries [ input "hello"; answer ])) "idempotent"
    }

let private io =
    testList
        "integration.journal"
        [
            testCaseTask "opening a root with missing history never initializes a replacement"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let path = tmp.Path "sessions/root/history.jsonl"

                    do!
                        task {
                            use writer = SessionWriter.Create(tmp.Root, meta "root") |> ok
                            do! writeAll writer [ input "original"; answer ]
                        }

                    File.Delete path
                    let opened = SessionWriter.OpenExisting(tmp.Root, "root")
                    Expect.equal (Result.map ignore opened) (Error "File not found.") "missing history"
                    Expect.isFalse (File.Exists path) "history stays missing"

                    Expect.throwsT<FileNotFoundException>
                        (fun () -> SessionWriter.OpenExistingOrThrow(tmp.Root, "root") |> ignore)
                        "lease released and ENOENT preserved"
                }

            testCaseTask "child append refuses to recreate a deleted history at a later sequence"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let child =
                        { meta "worker" with
                            role = SessionRole.Child
                            parentId = Some "root"
                            childName = Some "worker"
                        }

                    use writer = SessionWriter.Create(tmp.Root, child) |> ok
                    let! first = writer.Append(input "original")
                    let path = Path.Combine(writer.SessionDir, "history.jsonl")
                    File.Delete path
                    do! throwsTask<FileNotFoundException> (fun () -> writeAll writer [ answer ]) "missing history"
                    Expect.isFalse (File.Exists path) "no sequence-two file"
                    Expect.equal (writer.Entries()) [ first ] "failed append never published"
                }

            testCaseTask "child history releases idle descriptors but retains its lease and recovers appends"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    Galatea.UnixFileStatus.raiseOpenFileLimit ()
                    Galatea.UnixFileStatus.raiseOpenFileLimit ()

                    let openChild () =
                        SessionWriter.OpenExisting(tmp.Root, "worker", strictFsync = true) |> ok |> fst

                    let file = tmp.Path "sessions/worker/history.jsonl"

                    let checkIdle (writer: SessionWriter) =
                        Expect.isError (SessionWriter.OpenExisting(tmp.Root, "worker")) "session lease held"
                        Expect.equal (Journal.readEntries writer.SessionDir) (Ok(writer.Entries())) "flushed"
                        Expect.equal (mode file) 0o600 "private"

                        if OperatingSystem.IsLinux() then
                            let openHistory =
                                Directory.EnumerateFiles "/proc/self/fd"
                                |> Seq.exists (fun fd -> FileInfo(fd).LinkTarget = file)

                            Expect.isFalse openHistory "no idle history descriptor"

                    do!
                        task {
                            let m =
                                { meta "worker" with
                                    role = SessionRole.Child
                                    parentId = Some "root"
                                    childName = Some "worker"
                                }

                            use child = SessionWriter.Create(tmp.Root, m, strictFsync = true) |> ok
                            checkIdle child
                            do! writeAll child [ input "one"; answer ]
                            checkIdle child
                            File.AppendAllText(file, "torn")
                        }

                    do!
                        task {
                            use child = openChild ()
                            checkIdle child
                            do! writeAll child [ input "two"; answer ]
                            Expect.equal child.LastSeq 4L "continued after repair"
                            checkIdle child
                            File.Move(file, file + ".saved")
                            File.CreateSymbolicLink(file, file + ".saved") |> ignore

                            do!
                                throwsTask<IOException>
                                    (fun () -> task { let! _ = child.Append answer in return () })
                                    "no follow"

                            Expect.isTrue child.IsFaulted "failed history append requires reopen"
                            File.Delete file
                            File.Move(file + ".saved", file)
                        }

                    use reopened = openChild ()

                    Expect.equal
                        (reopened.Entries())
                        (entries [ input "one"; answer; input "two"; answer ])
                        "all entries"

                    checkIdle reopened
                }

            testCaseTask "live history snapshots include rewinds, reopen repair and concurrent appends"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let openWriter () =
                        SessionWriter.OpenExisting(tmp.Root, "s") |> ok |> fst

                    let check (writer: SessionWriter) =
                        Expect.equal
                            (writer.Entries())
                            (Journal.readEntries writer.SessionDir |> ok)
                            "cache matches disk"

                    do!
                        task {
                            use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                            Expect.isEmpty (writer.Entries()) "fresh"
                            do! writeAll writer [ input "one"; answer ]
                            let before = writer.Entries()
                            do! writeAll writer [ input "two"; answer; Event.Rewind 2L ]
                            Expect.equal before (entries [ input "one"; answer ]) "immutable prior snapshot"
                            check writer
                            let file = Path.Combine(writer.SessionDir, "history.jsonl")
                            File.Move(file, file + ".saved")

                            try
                                let! _ = writer.Append(Event.Rewind 2L)
                                Expect.equal (writer.Entries().Length) 6 "rewind validated without reopening history"
                            finally
                                File.Move(file + ".saved", file)

                            let! _ = writer.Append(model (calls [ read "unfinished" ]))
                            check writer
                        }

                    use reopened = openWriter ()
                    Expect.isGreaterThan reopened.LastSeq 7L "repair appended"
                    check reopened
                    let! _ = Array.init 1024 (fun i -> reopened.Append(input (string i))) |> Task.WhenAll
                    check reopened
                }

            testCaseTask "a blocked history publication bounds admission and defers close"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                    let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let first =
                        Task.Run<Entry>(fun () ->
                            writer.Append(
                                input "first",
                                fun _ commit ->
                                    ready.SetResult()
                                    release.Task.WaitAsync(TimeSpan.FromSeconds 10.).GetAwaiter().GetResult()
                                    commit ()
                            ))

                    do! ready.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                    let pending =
                        Array.init (Journal.maxPendingWrites - 1) (fun i -> writer.Append(input (string i)))

                    try
                        do!
                            throwsTask<SessionErrorException>
                                (fun () -> task { let! _ = writer.Append(input "extra") in () })
                                "backpressure"

                        let closing = (writer :> IAsyncDisposable).DisposeAsync()
                        Expect.isFalse closing.IsCompleted "still writing"
                        Expect.isError (SessionWriter.OpenExisting(tmp.Root, "s")) "lease held"
                    finally
                        release.TrySetResult() |> ignore

                    let! _ = first
                    let! _ = Task.WhenAll pending
                    do! (writer :> IAsyncDisposable).DisposeAsync()
                    use reopened = SessionWriter.OpenExisting(tmp.Root, "s") |> ok |> fst
                    Expect.equal reopened.LastSeq (int64 Journal.maxPendingWrites) "all accepted writes"
                }

            test "usage requires cacheWrite even when zero" {
                let parse s =
                    JsonPrimitives.parseObject (ReadOnlyMemory(bytes s)) Entry.read

                let old =
                    """{"seq":1,"event":"modelTurn","finalText":[],"usage":{"input":11,"cachedInput":6,"output":2}}"""

                Expect.isError (parse old) "missing required field"
                let entry = parse (old.Replace("\"output\"", "\"cacheWrite\":3,\"output\"")) |> ok

                Expect.equal
                    entry.event
                    (Event.ModelTurn(TurnContent.FinalText [], Some { usage with cacheWrite = 3L }))
                    "cache included once"
            }

            testCaseTask "every event, turn, block, scope, media and usage round trips"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s", strictFsync = true) |> ok
                    let! _ = writer.WriteFileAtomic media.fileId (Array.zeroCreate 20)
                    let! _ = writer.WriteFileAtomic "spill" "body"B

                    let scoped =
                        ContentBlock.Opaque(
                            {
                                provider = "p"
                                model = "m"
                                accountDigest = "a"
                                prefixDigest = Some "prefix"
                            },
                            "{}\n💡"
                        )

                    let blocks = [ ContentBlock.Text "x\n\u0000"; opaque; scoped ]

                    let events =
                        [
                            Event.Input(User, "hello\nworld", [ media ])
                            Event.ModelTurn(
                                TurnContent.ToolCalls [ TurnBlock.Content scoped; TurnBlock.Call(read "id") ],
                                Some usage
                            )
                            Event.ToolResult
                                {
                                    callId = "id"
                                    output =
                                        { output "data" with
                                            images = [ media ]
                                            spillId = Some "spill"
                                        }
                                }
                            Event.ModelTurn(TurnContent.FinalText blocks, None)
                            Event.Input(Notice, String.replicate 70000 "z", [])
                            Event.ModelTurn(TurnContent.Truncated blocks, Some usage)
                            model (TurnContent.Refused "reason")
                            Event.Compaction(4L, "summary", Some usage)
                            Event.Rewind 4L
                        ]

                    do! writeAll writer events
                    let records = entries events
                    Expect.equal (Journal.readEntries writer.SessionDir) (Ok records) "complete history"
                    Expect.equal (Journal.readAfterSeq writer.SessionDir 4L) (Ok(List.skip 4 records)) "read since"
                    let log = tmp.Path "sessions/s/history.jsonl"
                    Expect.equal (File.ReadAllLines(log).Length) events.Length "single line each"
                    Expect.equal (mode writer.SessionDir, mode log) (0o700, 0o600) "private"
                }
            test "OpenExisting never creates a missing session and reads metadata only after locking" {
                use tmp = new TempDir()
                let root = meta "root"

                let openRoot () =
                    SessionWriter.OpenExisting(tmp.Root, root.id)

                Expect.isError (openRoot ()) "missing"
                Expect.isFalse (Directory.Exists(tmp.Path "sessions")) "no new store"

                let latest =
                    { root with
                        title = "latest"
                        readOnly = true
                    }

                do
                    use writer = SessionWriter.Create(tmp.Root, root) |> ok
                    Expect.equal (Journal.readMeta writer.SessionDir) (Ok root) "initial metadata published"
                    tmp.Write "sessions/root/meta.json" "invalid" |> ignore

                    match openRoot () with
                    | Error "SessionBusy" -> ()
                    | result -> failtestf "Read meta before acquiring the lease: %O" result

                    writer.WriteMeta latest

                Expect.isError (SessionWriter.Create(tmp.Root, root)) "create cannot replace a session"
                Expect.isEmpty (Directory.GetDirectories(tmp.Path "sessions", ".staging-*")) "failed publish cleaned up"
                let link = Directory.CreateSymbolicLink(tmp.Path "alias", tmp.Root)

                Expect.isError
                    (SessionWriter.OpenExisting(link.FullName + "/", root.id))
                    "reject linked home with slash"

                let writer, loaded = openRoot () |> ok
                use _writer = writer
                Expect.equal loaded latest "the new writer sees the last durable metadata"
                Expect.isError (openRoot ()) "writer retained the lease"
            }

            test "session path checks distinguish missing and invalid directories before changing modes" {
                use tmp = new TempDir()
                let sessions = tmp.Dir "sessions"
                File.SetUnixFileMode(sessions, enum<UnixFileMode> 0o755)
                tmp.Write "sessions/file" "" |> ignore

                Directory.CreateSymbolicLink(tmp.Path "sessions/link", tmp.Path "missing")
                |> ignore

                for id, reason in
                    [
                        "missing", "File not found."
                        "file", "Expected a session directory."
                        "link", "Expected a session directory."
                    ] do
                    Expect.equal (Storage.protect (fun () -> Journal.readRoot tmp.Root id)) (Error reason) "reader"
                    Expect.equal (SessionWriter.OpenExisting(tmp.Root, id) |> Result.map ignore) (Error reason) "writer"
                    Expect.equal (mode sessions) 0o755 "no partial chmod"
            }

            test "worktree metadata requires a base commit and still defaults readOnly" {
                use tmp = new TempDir()

                tmp.Write
                    "sessions/legacy/meta.json"
                    """{"id":"legacy","role":"root","cwd":"/work","title":"old","model":"main","autonomy":"ask",
                        "addDirs":[{"path":"/more","readOnly":true}],
                        "worktree":{"path":"/work","branch":"saved","baseRepo":"/base"},
                        "createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}"""
                |> ignore

                let dir = tmp.Path "sessions/legacy"
                Expect.isError (Journal.readMeta dir) "missing base commit"
                let path = Path.Combine(dir, "meta.json")
                let json = File.ReadAllText path

                let writeCommit commit =
                    File.WriteAllText(
                        path,
                        json.Replace("\"/base\"", $"\"/base\",\"baseCommit\":\"{commit}\"", StringComparison.Ordinal)
                    )

                writeCommit ""
                Expect.isError (Journal.readMeta dir) "empty base cannot establish a clean checkout"
                writeCommit "abc"

                let loaded = Journal.readMeta dir |> ok
                Expect.isFalse loaded.readOnly "legacy root"
                Expect.equal loaded.addDirs [ "/more", true ] "additional directories"
                Expect.equal loaded.worktree.Value.baseCommit "abc" "required base commit"

                let blank =
                    { loaded with
                        worktree =
                            Some
                                { loaded.worktree.Value with
                                    baseCommit = " "
                                }
                    }

                Expect.throwsT<InvalidDataException>
                    (fun () -> Journal.encodeMeta blank |> ignore)
                    "no unreadable metadata"
            }

            test "rejected metadata releases the lease before any history repair" {
                use tmp = new TempDir()
                let path = tmp.Path "sessions/root/meta.json"

                do
                    use _writer = SessionWriter.Create(tmp.Root, meta "root") |> ok
                    ()

                let json = File.ReadAllText path
                File.WriteAllText(path, json.Replace("\"id\":\"root\"", "\"id\":\"other\"", StringComparison.Ordinal))
                let history = tmp.Write "sessions/root/history.jsonl" "torn"
                Expect.isError (SessionWriter.OpenExisting(tmp.Root, "root")) "wrong ID"
                Expect.equal (File.ReadAllText history) "torn" "not a validated writer"
                File.WriteAllText(path, json)
                use _writer = SessionWriter.OpenExisting(tmp.Root, "root") |> ok |> fst
                Expect.equal (File.ReadAllText history) "" "validated writer repaired tail"
            }

            testCaseTask "a draining writer hides the session before releasing its lease"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = meta "root"

                    let! hidden =
                        task {
                            use writer = SessionWriter.Create(tmp.Root, root) |> ok
                            do! writer.Drain()
                            let dir = writer.StageDelete(tmp.Root, [])
                            let name = Path.GetFileName dir
                            Expect.isTrue (name.StartsWith(".deleting-", StringComparison.Ordinal)) "reserved namespace"

                            Expect.isError
                                (Galatea.UnixFileStatus.tryAcquireLock (Path.Combine(dir, "lock")))
                                "still locked"

                            Expect.isError (SessionWriter.OpenExisting(tmp.Root, root.id)) "old path gone"
                            Expect.equal (Journal.listSessions tmp.Root false) (Ok []) "hidden from listing"
                            return dir
                        }

                    use _lease =
                        Galatea.UnixFileStatus.tryAcquireLock (Path.Combine(hidden, "lock")) |> ok

                    Expect.isError (SessionWriter.OpenExisting(tmp.Root, Path.GetFileName hidden)) "reserved ID"
                    Expect.isFalse (Directory.Exists(tmp.Path "sessions/root")) "never recreated"
                }

            test "explicit unlock releases a lock even if another reference delays close" {
                use tmp = new TempDir()
                let path = tmp.Path "lock"

                let acquire () =
                    Galatea.UnixFileStatus.tryAcquireLock path

                use lease = acquire () |> ok
                let handle = lease.Handle

                Galatea.UnixFileStatus.withDescriptor handle (fun _ ->
                    Expect.isError (acquire ()) "busy"
                    (lease :> IDisposable).Dispose()
                    use _next = acquire () |> ok
                    Expect.isError (acquire ()) "new owner is exclusive")

                Expect.isTrue handle.IsClosed "descriptor closed"
                use _again = acquire () |> ok
                ()
            }

            test "single writer, atomic metadata, root filtering and lock lifetime" {
                use tmp = new TempDir()
                let root = meta "root"

                let child =
                    { meta "child" with
                        role = SessionRole.Child
                        parentId = Some root.id
                        childName = Some "a"
                        worktree =
                            Some
                                {
                                    path = "/here"
                                    branch = "branch"
                                    baseRepo = "/base"
                                    baseCommit = "abc"
                                }
                    }

                let write () =
                    use writer = SessionWriter.Create(tmp.Root, root) |> ok
                    use other = SessionWriter.Create(tmp.Root, child) |> ok

                    match SessionWriter.OpenExisting(tmp.Root, root.id) with
                    | Error "SessionBusy" -> ()
                    | result -> failtestf "Expected busy, got %O" result

                    writer.WriteMeta { root with title = "old" }
                    writer.WriteMeta root
                    Expect.equal (Journal.readMeta other.SessionDir) (Ok child) "child"
                    Expect.equal (Journal.listSessions tmp.Root true) (Ok [ root ]) "root"
                    Expect.equal (Journal.listSessions tmp.Root false |> ok |> List.length) 2 "all"
                    Expect.equal (mode (tmp.Path "sessions/root/meta.json")) 0o600 "private meta"

                write ()
                Expect.isTrue (File.Exists(tmp.Path "sessions/root/lock")) "lock kept"
                use _again = SessionWriter.OpenExisting(tmp.Root, root.id) |> ok |> fst
                Expect.isError (SessionWriter.OpenExisting(tmp.Root, "../escape")) "unsafe id"
            }
            test "listing ignores fork staging and missing metadata but reports corrupt sessions" {
                use tmp = new TempDir()
                let root = meta "root"
                use _writer = SessionWriter.Create(tmp.Root, root) |> ok
                tmp.Write "sessions/.staging-fork/meta.json" "partial" |> ignore
                tmp.Write "sessions/.deleting-root/meta.json" "partial" |> ignore
                tmp.Dir "sessions/vanished" |> ignore
                Expect.equal (Journal.listSessions tmp.Root false) (Ok [ root ]) "only published sessions"
                tmp.Write "sessions/invalid/meta.json" "partial" |> ignore
                Expect.isError (Journal.listSessions tmp.Root false) "real corruption is visible"
            }
            testCaseTask "metadata accepts null options and rejects symlinks and FIFOs"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = meta "root"
                    use writer = SessionWriter.Create(tmp.Root, root, strictFsync = true) |> ok
                    let path = Path.Combine(writer.SessionDir, "meta.json")
                    let read () = Journal.readMeta writer.SessionDir
                    let options = """"parentId":null,"childName":null,"worktree":null,"""
                    File.WriteAllText(path, (File.ReadAllText path).Insert(1, options))
                    Expect.equal (read ()) (Ok root) "optional strings and object"
                    File.Move(path, tmp.Path "real")
                    File.CreateSymbolicLink(path, tmp.Path "real") |> ignore
                    Expect.isError (read ()) "linked metadata"
                    File.Delete path
                    do! rejectsFifo path read
                }
            testCaseTask "rewind zero clears an unsettled conversation"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                    do! writeAll writer [ input "failed" ]
                    Expect.isFalse (History.isSettledCutpoint (writer.Entries()) 0L) "zero is not a cutpoint"
                    Expect.isError (Journal.forkSession tmp.Root "s" 0L (meta "fork")) "no fork at zero"

                    let! reset = writer.Append(Event.Rewind 0L)
                    Expect.equal reset.seq 2L "reset is append-only"
                    Expect.isEmpty (History.activePath (writer.Entries())) "empty conversation"
                }

            testCaseTask "rejected rewinds and mismatched metadata leave the writer usable"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = meta "s"
                    use writer = SessionWriter.Create(tmp.Root, root, strictFsync = true) |> ok
                    Expect.throwsT<ArgumentException> (fun () -> writer.WriteMeta(meta "other")) "wrong ID"
                    Expect.equal (Journal.readMeta writer.SessionDir) (Ok root) "metadata unchanged"
                    let events = [ input "hello"; answer; model (calls [ read "pending" ]) ]
                    do! writeAll writer events

                    for target in [ -1L; 1L; 3L; 99L ] do
                        do!
                            throwsTask<ArgumentException>
                                (fun () ->
                                    task {
                                        let! _ = writer.Append(Event.Rewind target)
                                        ()
                                    })
                                "unsettled or absent cut"

                    let! next = writer.Append(Event.Rewind 2L)
                    Expect.equal next.seq 4L "no sequence gaps"

                    Expect.equal
                        (Journal.readEntries writer.SessionDir)
                        (Ok(entries events @ [ next ]))
                        "only settled rewind"
                }
            testCaseTask "unterminated JSON, including an incomplete multibyte character, is writer-only recovery"
            <| fun () -> task { do! withTail (Array.append "{\"seq\":2,"B [| 0xf0uy |]) }
            testCaseTask "NUL-padded torn write is writer-only recovery"
            <| fun () ->
                task {
                    do! withTail (Array.append "partial"B (Array.zeroCreate 64))
                    do! withTail (Array.zeroCreate 66000)
                }
            testCaseTask "a malformed terminated line anywhere is never truncated, even for filtered reads"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let! dir =
                        task {
                            use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                            do! writeAll writer [ input "x"; answer ]
                            return writer.SessionDir
                        }

                    let path = Path.Combine(dir, "history.jsonl")
                    let clean = File.ReadAllBytes path

                    for bad in [ "oops\n"B; "{}\n"B; "\n"B; "\000\n"B; clean; Array.append "oops\n"B clean ] do
                        let dirty = Array.concat [ clean; bad; "tail"B ]
                        File.WriteAllBytes(path, dirty)
                        Expect.isError (Journal.readAfterSeq dir 999L) "all lines checked"
                        Expect.isError (SessionWriter.OpenExisting(tmp.Root, "s")) "writer refuses"
                        Expect.equal (File.ReadAllBytes path) dirty "no data lost"

                    File.WriteAllBytes(path, clean)
                    use _again = SessionWriter.OpenExisting(tmp.Root, "s") |> ok |> fst
                    ()
                }
            testCaseTask "pending calls reject input and compaction until all results commit"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                    let start = [ input "run"; answer; model (calls [ read "1"; read "2" ]); reply "1" ]
                    do! writeAll writer start

                    for event in
                        [
                            input "late"
                            Event.Input(Notice, "late", [])
                            Event.Compaction(2L, "old", None)
                        ] do
                        do!
                            throwsTask<InvalidDataException>
                                (fun () -> writeAll writer [ event ])
                                "pending call cannot be buried"

                    Expect.isFalse writer.IsFaulted "validation leaves the writer usable"
                    Expect.equal (Journal.readEntries writer.SessionDir) (Ok(entries start)) "no partial append"
                    do! writeAll writer [ reply "2"; Event.Compaction(2L, "old", None); input "late" ]
                    Expect.equal writer.LastSeq 7L "no sequence gaps"
                }
            testCaseTask "rejected rewinds retain pending IDs and settled rewinds discard only abandoned calls"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "root") |> ok
                    let call = model (calls [ read "reused" ])
                    do! writeAll writer [ input "first"; call; reply "reused"; input "second"; call ]
                    do! throwsTask<ArgumentException> (fun () -> writeAll writer [ Event.Rewind 5L ]) "unsettled"

                    do!
                        throwsTask<InvalidDataException>
                            (fun () -> writeAll writer [ input "late" ])
                            "pending after refusal"

                    do!
                        writeAll
                            writer
                            [
                                Event.Rewind 3L
                                Event.Compaction(3L, "summary", None)
                                input "third"
                                answer
                            ]

                    let fork = Journal.forkSession tmp.Root "root" writer.LastSeq (meta "fork")
                    Expect.isOk fork "settled active path"
                    use copy = SessionWriter.OpenExisting(tmp.Root, "fork") |> ok |> fst
                    do! writeAll copy [ input "new"; call; reply "other" ]
                    do! throwsTask<InvalidDataException> (fun () -> writeAll copy [ input "late" ]) "unknown result"
                    do! writeAll copy [ reply "reused"; input "accepted" ]
                }

            testCaseTask "reopen repairs missing results once before new input"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let start = [ input "run"; model (calls [ read "1"; read "2" ]); reply "1" ]

                    do!
                        task {
                            use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                            do! writeAll writer start
                        }

                    for _ in 1..2 do
                        use writer = SessionWriter.OpenExisting(tmp.Root, "s") |> ok |> fst
                        let repaired = start @ History.repair (entries start)
                        Expect.equal (Journal.readEntries writer.SessionDir) (Ok(entries repaired)) "one repair"

                    use recovered = SessionWriter.OpenExisting(tmp.Root, "s") |> ok |> fst
                    do! writeAll recovered [ Event.Compaction(4L, "settled", None); input "after recovery" ]
                }
            testCaseTask "files are immutable, private and present before pointers"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok

                    do!
                        (throwsTask<InvalidDataException>
                            (fun () ->
                                task {
                                    let! _ = writer.Append(Event.Input(User, "", [ media ]))
                                    ()
                                })
                            "missing")

                    let! path = writer.WriteFileAtomic "a" "abc"B

                    do!
                        (throwsTask<IOException>
                            (fun () ->
                                task {
                                    let! _ = writer.WriteFileAtomic "a" "second"B
                                    ()
                                })
                            "immutable")

                    do!
                        (throwsTask<InvalidDataException>
                            (fun () ->
                                task {
                                    let! _ = writer.WriteFileAtomic "../bad" "second"B
                                    ()
                                })
                            "traversal")

                    Expect.equal (File.ReadAllText path, mode path) ("abc", 0o600) "original"
                    Expect.equal (Directory.GetFiles(tmp.Path "sessions/s/files")) [| path |] "no leaked temp"
                    Expect.equal (Journal.readEntries writer.SessionDir) (Ok []) "no dangling pointer"
                }
            test "recovery never truncates a symlink target" {
                use tmp = new TempDir()
                let outside = tmp.Write "other" "unterminated"

                do
                    use _writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                    ()

                File.Delete(tmp.Path "sessions/s/history.jsonl")
                File.CreateSymbolicLink(tmp.Path "sessions/s/history.jsonl", outside) |> ignore
                Expect.isError (SessionWriter.OpenExisting(tmp.Root, "s")) "no-follow history"
                Expect.equal (File.ReadAllText outside) "unterminated" "no truncation"
            }
            testCaseTask "missing objects cannot leave a partially visible fork or occupy its ID"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                    let! path = writer.WriteFileAtomic media.fileId "image"B
                    do! writeAll writer [ Event.Input(User, "hi", [ media ]); answer ]

                    let fork () =
                        Journal.forkSession tmp.Root "s" 2L (meta "fork")

                    File.Move(path, path + ".saved")
                    Expect.isError (fork ()) "missing"
                    Expect.equal (Directory.GetDirectories(tmp.Path "sessions")) [| writer.SessionDir |] "no orphan"
                    File.Move(path + ".saved", path)
                    Expect.equal (fork ()) (Ok(tmp.Path "sessions/fork")) "retry"
                    use copy = SessionWriter.OpenExisting(tmp.Root, "fork") |> ok |> fst
                    let! next = copy.Append(input "next")
                    Expect.equal next.seq 3L "fork is resumable"
                }
            testCaseTask "concurrent appends serialize without sequence gaps"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok
                    let! results = Task.WhenAll [| for i in 1..32 -> writer.Append(input (string i)) |]
                    let records = Journal.readEntries writer.SessionDir |> ok
                    Expect.equal records (results |> Array.sortBy _.seq |> Array.toList) "linearized"
                    Expect.equal (records |> List.map _.seq) [ 1L .. 32L ] "no gaps"
                }
            testCaseTask "fork selects active prefix, remaps compaction, copies only referenced objects"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Create(tmp.Root, meta "s") |> ok

                    for id in [ "image"; "output"; "spill"; "dropped"; "later" ] do
                        let! _ = writer.WriteFileAtomic id (bytes id)
                        ()

                    let events =
                        [
                            Event.Input(User, "", [ media ])
                            answer
                            Event.Input(User, "", [ { media with fileId = "dropped" } ])
                            answer
                            Event.Rewind 2L
                            model (calls [ read "a" ])
                            Event.ToolResult
                                {
                                    callId = "a"
                                    output =
                                        { output "" with
                                            images = [ { media with fileId = "output" } ]
                                            spillId = Some "spill"
                                        }
                                }
                            Event.Compaction(7L, "new", None)
                            Event.Input(User, "", [ { media with fileId = "later" } ])
                            answer
                        ]

                    do! writeAll writer events

                    let fork cut =
                        Journal.forkSession tmp.Root "s" cut (meta "copy")

                    Expect.isError (fork 4L) "rewound"
                    Expect.isError (fork 6L) "pending"
                    let dir = fork 8L |> ok
                    let log = Journal.readEntries dir |> ok

                    Expect.equal
                        (List.last log)
                        {
                            seq = 5L
                            event = Event.Compaction(4L, "new", None)
                        }
                        "cutoff"

                    Expect.equal (log |> List.map _.seq) [ 1L .. 5L ] "renumbered"

                    let files =
                        Directory.GetFiles(Path.Combine(dir, "files"))
                        |> Array.map File.ReadAllText
                        |> Array.sort

                    Expect.equal files [| "image"; "output"; "spill" |] "pre-cut only"
                    Expect.equal (Journal.readMeta dir |> ok).id "copy" "metadata"
                    Expect.isError (fork 8L) "existing fork"
                    Expect.equal (Journal.readEntries writer.SessionDir) (Ok(entries events)) "source unchanged"
                }
        ]

let tests = testList "journal" [ noteTests; io ]
