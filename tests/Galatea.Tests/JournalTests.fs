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
        let openWriter () = SessionWriter.Open(tmp.Root, "r") |> ok

        let! dir =
            task {
                use writer = openWriter ()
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
            testCaseTask "child history releases idle descriptors but retains its lease and recovers appends"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    Galatea.UnixFileStatus.raiseOpenFileLimit ()
                    Galatea.UnixFileStatus.raiseOpenFileLimit ()

                    let openChild () =
                        SessionWriter.Open(tmp.Root, "worker", keepStreamOpen = false, strictFsync = true)
                        |> ok

                    let file = tmp.Path "sessions/worker/history.jsonl"

                    let checkIdle (writer: SessionWriter) =
                        Expect.isError (SessionWriter.Open(tmp.Root, "worker")) "session lease held"
                        Expect.equal (Journal.readEntries writer.SessionDir) (Ok(writer.Entries())) "flushed"
                        Expect.equal (mode file) 0o600 "private"

                        if OperatingSystem.IsLinux() then
                            let openHistory =
                                Directory.EnumerateFiles "/proc/self/fd"
                                |> Seq.exists (fun fd -> FileInfo(fd).LinkTarget = file)

                            Expect.isFalse openHistory "no idle history descriptor"

                    do!
                        task {
                            use child = openChild ()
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
                    let openWriter () = SessionWriter.Open(tmp.Root, "s") |> ok

                    let check (writer: SessionWriter) =
                        Expect.equal
                            (writer.Entries())
                            (Journal.readEntries writer.SessionDir |> ok)
                            "cache matches disk"

                    do!
                        task {
                            use writer = openWriter ()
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

            testCaseTask "close waits for admitted board writes and refuses new posts"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Open(tmp.Root, "s") |> ok

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let pause file bytes =
                        ValueTask(
                            task {
                                do! release.Task.WaitAsync(Fixtures.timeout)
                                do! Journal.writeBoard file bytes
                            }
                            :> Task
                        )

                    let post () =
                        writer.AppendBoardPostAsync(
                            pause,
                            (fun () -> 0L),
                            "user",
                            [],
                            "pending",
                            fun commit -> commit ()
                        )

                    let posts = Array.init 12 (fun _ -> post ())
                    let closed = (writer :> IAsyncDisposable).DisposeAsync().AsTask()

                    try
                        Expect.isFalse closed.IsCompleted "writer lease retained"
                        Expect.isError (SessionWriter.Open(tmp.Root, "s")) "no racing second writer"

                        do!
                            throwsTask<ObjectDisposedException>
                                (fun () -> task { let! _ = post () in return () })
                                "closed admission"
                    finally
                        release.TrySetResult() |> ignore

                    let! results = Task.WhenAll posts
                    do! closed.WaitAsync(Fixtures.timeout)
                    use next = SessionWriter.Open(tmp.Root, "s") |> ok

                    Expect.equal (next.ReadBoard()) (List.ofArray results) "all admitted writes persisted in order"
                }

            testCaseTask "board lazy creation, private append, rewind replay and strict torn tail recovery"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let dir = tmp.Path "sessions/s"
                    let path = Path.Combine(dir, "board.jsonl")

                    let openWriter () =
                        SessionWriter.Open(tmp.Root, "s", strictFsync = true) |> ok

                    do!
                        task {
                            use writer = openWriter ()
                            do! writeAll writer [ input "one"; answer; input "two"; answer; input "three"; answer ]
                        }

                    let kept =
                        use writer = openWriter ()
                        Expect.equal (Journal.readBoard dir) (Ok []) "no board yet"
                        writer.AppendBoardRewind 0L
                        Expect.isFalse (File.Exists path) "empty reads and rewinds are lazy"
                        let first = writer.AppendBoardPost(2L, "user", [ "a"; "root" ], "α\nβ")
                        let second = writer.AppendBoardPost(5L, "a", [], "discard")
                        Expect.equal (first.seq, second.seq) (1L, 2L) "independent cursor"
                        let prefix = File.ReadAllBytes path
                        writer.AppendBoardRewind 2L
                        Expect.equal (mode path) 0o600 "private"
                        let data = File.ReadAllBytes path
                        Expect.equal data[.. prefix.Length - 1] prefix "append only"
                        Expect.equal (Array.last data) 10uy "LF committed"
                        let lines = File.ReadAllLines path
                        Expect.equal lines.Length 3 "one line per record"
                        Expect.stringContains lines[2] "\"toRootSeq\":2" "marker"
                        Expect.equal (writer.ReadBoard()) [ first ] "in-memory view"
                        first

                    let clean = File.ReadAllBytes path
                    File.AppendAllBytes(path, [| 123uy; 0uy; 255uy |])
                    Expect.equal (Journal.readBoard dir) (Ok [ kept ]) "ignore unterminated suffix"
                    Expect.equal (FileInfo(path).Length) (int64 clean.Length + 3L) "read never truncates"
                    use recovered = openWriter ()
                    Expect.equal (File.ReadAllBytes path) clean "truncate on open"
                    let next = recovered.AppendBoardPost(6L, "root", [ "all" ], "next")
                    Expect.equal next.seq 4L "rewind consumes a sequence"
                    Expect.equal (Journal.readBoard dir) (Ok [ kept; next ]) "replay does not resurrect posts"
                }
            testCaseTask "standalone board rewind refills an evicted prefix even when history stays active"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let openWriter () = SessionWriter.Open(tmp.Root, "s") |> ok

                    do!
                        task {
                            use writer = openWriter ()
                            do! writeAll writer [ input "one"; answer; input "two"; answer ]

                            let post rootSeq i =
                                writer.AppendBoardPostAsync(
                                    Journal.writeBoard,
                                    (fun () -> rootSeq),
                                    "root",
                                    [],
                                    string i,
                                    fun commit -> commit ()
                                )

                            let! _ =
                                Array.init 1050 (fun i -> post (if i < 1030 then 2L else 4L) i) |> Task.WhenAll

                            Expect.equal (writer.ReadBoard() |> List.map _.seq) [ 27L .. 1050L ] "newest posts"
                        }

                    do
                        use writer = openWriter ()
                        Expect.equal (writer.ReadBoard() |> List.map _.seq) [ 27L .. 1050L ] "reopen"
                        writer.AppendBoardRewind 2L
                        Expect.equal (writer.ReadBoard() |> List.map _.seq) [ 7L .. 1030L ] "refill"
                        writer.AppendBoardPost(4L, "root", [], "new") |> ignore

                    use writer = openWriter ()
                    let expected = [ yield! [ 8L .. 1030L ]; 1052L ]
                    Expect.equal (writer.ReadBoard() |> List.map _.seq) expected "later post survives the marker"
                    Expect.equal (Journal.readBoard writer.SessionDir) (Ok(writer.ReadBoard())) "read-only replay"
                }

            testCaseTask "failed full-window replay blocks posts until the missing rewind is repaired"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let openWriter () = SessionWriter.Open(tmp.Root, "s") |> ok

                    do!
                        task {
                            use writer = openWriter ()
                            do! writeAll writer [ input "one"; answer; input "two"; answer ]

                            let post rootSeq =
                                writer.AppendBoardPostAsync(
                                    Journal.writeBoard,
                                    (fun () -> rootSeq),
                                    "root",
                                    [],
                                    "post",
                                    fun f -> f ()
                                )

                            let! _ = Array.init Journal.maxBoardPosts (fun _ -> post 4L) |> Task.WhenAll
                            let! _ = writer.Append(Event.Rewind 2L)
                            let path = Path.Combine(writer.SessionDir, Journal.boardFileName)
                            File.Move(path, path + ".saved")
                            let! error = writer.AppendBoardRewindAsync(Journal.writeBoard, 2L, fun f -> f ())
                            File.Move(path + ".saved", path)
                            Expect.isSome error "replay failed before writing a marker"
                            Expect.isEmpty (writer.ReadBoard()) "live view advanced"

                            do!
                                throwsTask<IOException>
                                    (fun () -> task { let! _ = post 2L in return () })
                                    "restoring the file cannot bypass the missing marker"
                        }

                    use recovered = openWriter ()
                    Expect.isEmpty (recovered.ReadBoard()) "discarded posts stay discarded"
                    Expect.equal recovered.LastBoardSeq (int64 Journal.maxBoardPosts + 1L) "repaired once"
                }

            testCaseTask "board recovery heals a missing rewind once and retains the active tip across reopen"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let dir = tmp.Path "sessions/s"
                    let file = Path.Combine(dir, "board.jsonl")
                    let openWriter () = SessionWriter.Open(tmp.Root, "s") |> ok

                    let! kept =
                        task {
                            use writer = openWriter ()
                            do! writeAll writer [ input "one"; answer; input "two"; answer ]
                            let kept = writer.AppendBoardPost(2L, "root", [], "kept")
                            writer.AppendBoardPost(4L, "user", [], "stale") |> ignore
                            let! _ = writer.Append(Event.Rewind 2L)
                            return kept
                        }

                    Expect.equal (Journal.readBoard dir) (Ok [ kept ]) "read-only reconciliation"
                    Expect.equal (File.ReadAllLines file).Length 2 "read never repairs"

                    do
                        use recovered = openWriter ()

                        Expect.equal
                            (recovered.LastSeq, recovered.InitialRootSeq)
                            (5L, 2L)
                            "distinct journal and root tips"

                        Expect.equal (recovered.ReadBoard()) [ kept ] "discard abandoned branch"

                        Expect.stringContains
                            ((File.ReadAllLines file)[2])
                            "\"toRootSeq\":2"
                            "persist the missing marker"

                    use reopened = openWriter ()
                    Expect.equal (reopened.ReadBoard()) [ kept ] "repair is stable"
                    Expect.equal reopened.LastBoardSeq 3L "only one marker"
                }

            testCaseTask "board reconciliation drops a hole even when history has advanced past it"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let openWriter () = SessionWriter.Open(tmp.Root, "s") |> ok

                    let! kept =
                        task {
                            use writer = openWriter ()
                            do! writeAll writer [ input "one"; answer; input "two"; answer ]
                            writer.AppendBoardPost(4L, "root", [], "dropped") |> ignore
                            do! writeAll writer [ Event.Rewind 2L; input "three"; answer ]
                            return writer.AppendBoardPost(7L, "user", [], "current")
                        }

                    let fork = Journal.forkSession tmp.Root "s" 7L (meta "copy") |> ok
                    Expect.equal (Journal.readBoard fork) (Ok [ { kept with rootSeq = 4L } ]) "fork excludes the gap"

                    for _ in 1..2 do
                        use writer = openWriter ()
                        Expect.equal (writer.ReadBoard()) [ kept ] "keep the later branch"
                        Expect.equal writer.LastBoardSeq 3L "repair exactly once"
                }

            test "board rejects symlinks on read, recovery and lazy creation" {
                use tmp = new TempDir()
                let outside = tmp.Write "other" "untouched"
                let dir = tmp.Dir "sessions/s"
                let file = Path.Combine(dir, "board.jsonl")

                do
                    use writer = SessionWriter.Open(tmp.Root, "s") |> ok
                    File.CreateSymbolicLink(file, outside) |> ignore

                    Expect.throwsT<IOException>
                        (fun () -> writer.AppendBoardPost(0L, "root", [], "spoof") |> ignore)
                        "reject late link"

                Expect.isError (Journal.readBoard dir) "reject read"
                Expect.isError (SessionWriter.Open(tmp.Root, "s")) "reject recovery"
                Expect.equal (File.ReadAllText outside) "untouched" "target unchanged"
            }
            testCaseTask "board forks isolate active posts, remap rewind gaps and stage only surviving rows"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use source = SessionWriter.Open(tmp.Root, "s") |> ok

                    do!
                        writeAll
                            source
                            [
                                input "one"
                                answer
                                input "two"
                                answer
                                Event.Rewind 2L
                                input "three"
                                answer
                                input "four"
                                answer
                            ]

                    let post n t =
                        source.AppendBoardPost(n, "root", [], t)

                    let _ = post 4L "dropped"
                    source.AppendBoardRewind 2L
                    let kept = post 7L "kept"
                    let later = post 9L "later"

                    let fork name cut =
                        Journal.forkSession tmp.Root "s" cut (meta name) |> ok

                    let empty = fork "empty" 2L
                    Expect.isFalse (File.Exists(Path.Combine(empty, "board.jsonl"))) "no surviving posts"
                    let dir = fork "copy" 7L
                    let path = Path.Combine(dir, "board.jsonl")
                    Expect.equal (mode path) 0o600 "private copy"
                    Expect.equal (File.ReadAllLines path).Length 1 "no markers or dropped records"
                    use copy = SessionWriter.Open(tmp.Root, "copy") |> ok
                    Expect.equal (copy.ReadBoard()) [ { kept with rootSeq = 4L } ] "same cut in renumbered history"
                    let next = copy.AppendBoardPost(4L, "user", [], "fork only")
                    Expect.equal next.seq (kept.seq + 1L) "resume after retained post"
                    Expect.equal (source.ReadBoard()) [ kept; later ] "source unaffected"
                    let _ = post 9L "source only"
                    Expect.equal (Journal.readBoard dir) (Ok(copy.ReadBoard())) "independent copies"
                }
            testCaseTask "every event, turn, block, scope, media and usage round trips"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Open(tmp.Root, "s", strictFsync = true) |> ok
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
                    use writer = SessionWriter.Open(tmp.Root, root.id) |> ok
                    use other = SessionWriter.Open(tmp.Root, child.id) |> ok

                    match SessionWriter.Open(tmp.Root, root.id) with
                    | Error "SessionBusy" -> ()
                    | result -> failtestf "Expected busy, got %O" result

                    writer.WriteMeta { root with title = "old" }
                    writer.WriteMeta root
                    other.WriteMeta child
                    Expect.equal (Journal.readMeta other.SessionDir) (Ok child) "child"
                    Expect.equal (Journal.listSessions tmp.Root true) (Ok [ root ]) "root"
                    Expect.equal (Journal.listSessions tmp.Root false |> ok |> List.length) 2 "all"
                    Expect.equal (mode (tmp.Path "sessions/root/meta.json")) 0o600 "private meta"

                write ()
                Expect.isTrue (File.Exists(tmp.Path "sessions/root/lock")) "lock kept"
                use _again = SessionWriter.Open(tmp.Root, root.id) |> ok
                Expect.isError (SessionWriter.Open(tmp.Root, "../escape")) "unsafe id"
            }
            test "listing ignores fork staging and missing metadata but reports corrupt sessions" {
                use tmp = new TempDir()
                let root = meta "root"
                use writer = SessionWriter.Open(tmp.Root, root.id) |> ok
                writer.WriteMeta root
                tmp.Write "sessions/.staging-fork/meta.json" "partial" |> ignore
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
                    use writer = SessionWriter.Open(tmp.Root, root.id, strictFsync = true) |> ok
                    writer.WriteMeta root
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
            testCaseTask "rejected rewinds and mismatched metadata leave the writer usable"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let root = meta "s"
                    use writer = SessionWriter.Open(tmp.Root, root.id, strictFsync = true) |> ok
                    writer.WriteMeta root
                    Expect.throwsT<ArgumentException> (fun () -> writer.WriteMeta(meta "other")) "wrong ID"
                    Expect.equal (Journal.readMeta writer.SessionDir) (Ok root) "metadata unchanged"
                    let events = [ input "hello"; answer; model (calls [ read "pending" ]) ]
                    do! writeAll writer events

                    for target in [ 1L; 3L; 99L ] do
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
                            use writer = SessionWriter.Open(tmp.Root, "s") |> ok
                            do! writeAll writer [ input "x"; answer ]
                            return writer.SessionDir
                        }

                    let path = Path.Combine(dir, "history.jsonl")
                    let clean = File.ReadAllBytes path

                    for bad in [ "oops\n"B; "{}\n"B; "\n"B; "\000\n"B; clean; Array.append "oops\n"B clean ] do
                        let dirty = Array.concat [ clean; bad; "tail"B ]
                        File.WriteAllBytes(path, dirty)
                        Expect.isError (Journal.readAfterSeq dir 999L) "all lines checked"
                        Expect.isError (SessionWriter.Open(tmp.Root, "s")) "writer refuses"
                        Expect.equal (File.ReadAllBytes path) dirty "no data lost"

                    File.WriteAllBytes(path, clean)
                    use _again = SessionWriter.Open(tmp.Root, "s") |> ok
                    ()
                }
            testCaseTask "reopen repairs missing results once before new input"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let start = [ input "run"; model (calls [ read "1"; read "2" ]); reply "1" ]

                    do!
                        task {
                            use writer = SessionWriter.Open(tmp.Root, "s") |> ok
                            do! writeAll writer start
                        }

                    for _ in 1..2 do
                        use writer = SessionWriter.Open(tmp.Root, "s") |> ok
                        let repaired = start @ History.repair (entries start)
                        Expect.equal (Journal.readEntries writer.SessionDir) (Ok(entries repaired)) "one repair"
                }
            testCaseTask "files are immutable, private and present before pointers"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Open(tmp.Root, "s") |> ok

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
                tmp.Dir "sessions/s" |> ignore
                File.CreateSymbolicLink(tmp.Path "sessions/s/history.jsonl", outside) |> ignore
                Expect.isError (SessionWriter.Open(tmp.Root, "s")) "no-follow history"
                Expect.equal (File.ReadAllText outside) "unterminated" "no truncation"
            }
            testCaseTask "missing objects cannot leave a partially visible fork or occupy its ID"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Open(tmp.Root, "s") |> ok
                    let! path = writer.WriteFileAtomic media.fileId "image"B
                    do! writeAll writer [ Event.Input(User, "hi", [ media ]); answer ]

                    let fork () =
                        Journal.forkSession tmp.Root "s" 2L (meta "fork")

                    File.Move(path, path + ".saved")
                    Expect.isError (fork ()) "missing"
                    Expect.equal (Directory.GetDirectories(tmp.Path "sessions")) [| writer.SessionDir |] "no orphan"
                    File.Move(path + ".saved", path)
                    Expect.equal (fork ()) (Ok(tmp.Path "sessions/fork")) "retry"
                    use copy = SessionWriter.Open(tmp.Root, "fork") |> ok
                    let! next = copy.Append(input "next")
                    Expect.equal next.seq 3L "fork is resumable"
                }
            testCaseTask "concurrent appends serialize without sequence gaps"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Open(tmp.Root, "s") |> ok
                    let! results = Task.WhenAll [| for i in 1..32 -> writer.Append(input (string i)) |]
                    let records = Journal.readEntries writer.SessionDir |> ok
                    Expect.equal records (results |> Array.sortBy _.seq |> Array.toList) "linearized"
                    Expect.equal (records |> List.map _.seq) [ 1L .. 32L ] "no gaps"
                }
            testCaseTask "fork selects active prefix, remaps compaction, copies only referenced objects"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    use writer = SessionWriter.Open(tmp.Root, "s") |> ok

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
