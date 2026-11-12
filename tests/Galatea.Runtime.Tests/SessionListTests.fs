module Galatea.Runtime.SessionListTests

open System
open System.IO
open System.Text.Json.Nodes
open System.Text.Json
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private source = InputSource.User

let private body value = Content.text limits value |> ok

let private admitText (store: Store) directory selector requestId text contextOnly =
    let admission =
        { requestId = requestId
          selector = selector
          requestedWorkdir = None
          binding =
            { model = "test"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = directory
              tools = Set.empty }
          content = body text }

    match contextOnly with
    | Some label -> store.AdmitMessage(limits, admission, contextOnly = label) |> ok
    | None -> store.AdmitMessage(limits, admission) |> ok

let private temporary action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-session-list-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory directory |> ok

        let admit selector requestId contextOnly =
            admitText store directory selector requestId requestId contextOnly

        action store admit directory
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let private list (store: Store) cursor pageSize =
    store.ListSessions(true, None, None, None, cursor, pageSize) |> ok

let tests =
    testList
        "session list"
        [ testList
              "integration"
              [ testCase "budget refusals preserve controls and history while equal budgets clear the block"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let receipt = admit "budget" "seed" None

                        let budget request amount =
                            store.ApplyControl(
                                limits,
                                receipt.session,
                                request,
                                source,
                                SessionControl.Budget amount,
                                Instant 1L
                            )

                        budget "zero" 0L |> ok |> ignore

                        Expect.equal
                            (store.Controls receipt.session |> ok).budget
                            (Some 0L)
                            "zero is a valid first ceiling"

                        budget "initial" 1200L |> ok |> ignore
                        store.PauseBudget receipt.session |> ok |> ignore
                        let before = store.Controls receipt.session |> ok

                        let position =
                            (store.SessionStatus receipt.session |> ok |> Option.get).historyPosition

                        Expect.isTrue before.budgetPaused "the exhausted ceiling is blocked"

                        for request, amount in [ "negative", -1L; "decrease", 1199L ] do
                            Expect.equal
                                (budget request amount)
                                (Error "Budget must be nonnegative and cannot decrease.")
                                "invalid ceilings are recoverable refusals"

                            Expect.equal
                                (store.Controls receipt.session |> ok)
                                before
                                "refusal preserves the block and ceiling"

                            Expect.equal
                                (store.SessionStatus receipt.session |> ok |> Option.get).historyPosition
                                position
                                "refusal commits no control record"

                        budget "equal" 1200L |> ok |> ignore

                        Expect.isFalse
                            (store.Controls receipt.session |> ok).budgetPaused
                            "an equal ceiling permits another capacity check"

                        budget "increase" 2000L |> ok |> ignore

                        Expect.equal
                            (store.Controls receipt.session |> ok).budget
                            (Some 2000L)
                            "a larger ceiling is committed")
                testCase "exact retained Session read preserves ended metadata"
                <| fun () ->
                    temporary (fun store admit directory ->
                        let receipt = admit "archived" "seed" (Some "shell")

                        store.ApplyControl(
                            limits,
                            receipt.session,
                            "budget",
                            source,
                            SessionControl.Budget 1200L,
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        store.ApplyControl(limits, receipt.session, "close", source, SessionControl.Close, Instant 2L)
                        |> ok
                        |> ignore

                        let read includeEnded =
                            store.ListSessions(includeEnded, None, None, None, None, 30, sessionId = receipt.session)
                            |> ok

                        let retained = read true
                        Expect.equal retained.sessions.Length 1 "exact query returns the ended Session"
                        Expect.isNone retained.continuation "exact query has no next page"
                        Expect.equal retained.sessions.Head.state SessionState.Ended "state remains ended"

                        Expect.equal
                            retained.sessions.Head.session.binding.workingDirectory
                            directory
                            "binding is retained"

                        Expect.equal (store.Controls receipt.session |> ok).budget (Some 1200L) "budget is retained"
                        Expect.isEmpty (read false).sessions "ordinary open list omits ended")
                testCase "manual title persists across reopen and keeps history unchanged"
                <| fun () ->
                    temporary (fun store admit directory ->
                        let receipt = admit "main" "first" None
                        let before = list store None 10 |> fun page -> page.sessions.Head.lastActivity
                        let inputsBefore = store.PendingInputs receipt.session |> ok

                        Expect.isNone (store.Session receipt.session |> ok |> Option.get).title "new title is absent"
                        Expect.isTrue (store.SetSessionTitle(receipt.session, "  Fix login  ") |> ok) "sets title"

                        Expect.isFalse
                            (store.SetSessionTitle(receipt.session, "Fix login") |> ok)
                            "saving the same title makes no change"

                        Expect.equal
                            (store.Session receipt.session |> ok |> Option.get).title
                            (Some "Fix login")
                            "title is normalized"

                        Expect.equal (store.PendingInputs receipt.session |> ok) inputsBefore "rename adds no Input"

                        Expect.equal
                            ((list store None 10).sessions.Head.lastActivity)
                            before
                            "rename leaves history position untouched"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory directory |> ok

                        Expect.equal
                            (reopened.Session receipt.session |> ok |> Option.get).title
                            (Some "Fix login")
                            "title survives reopen"

                        Expect.isTrue
                            (reopened.SetSessionTitle(receipt.session, "Manual second name") |> ok)
                            "manual rename replaces title")
                testCase "title validation uses grapheme count and rejects blank or multiline text"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let receipt = admit "main" "first" None
                        Expect.isError (store.SetSessionTitle(receipt.session, "  ")) "blank rejected"
                        Expect.isError (store.SetSessionTitle(receipt.session, "one\ntwo")) "newline rejected"

                        Expect.isError
                            (store.SetSessionTitle(receipt.session, "one\u2028two"))
                            "line separator rejected"

                        Expect.isError
                            (store.SetSessionTitle(receipt.session, String.replicate 81 "a"))
                            "more than 80 elements rejected"

                        Expect.isTrue
                            (store.SetSessionTitle(receipt.session, String.replicate 80 "👩‍💻") |> ok)
                            "joined emoji count as graphemes")
                testCase "preview uses first nonblank ordinary message and survives payload removal"
                <| fun () ->
                    temporary (fun store _ directory ->
                        let first = admitText store directory "main" "context" "shell output" (Some "shell")
                        Expect.equal (store.SessionPreview first.session |> ok) "" "context-only text is skipped"
                        admitText store directory "main" "blank" "  \n " None |> ignore
                        Expect.equal (store.SessionPreview first.session |> ok) "" "blank text is skipped"

                        admitText store directory "main" "actual" "  Fix  login\n   then retry  " None
                        |> ignore

                        admitText store directory "main" "later" "A later message" None |> ignore

                        Expect.equal
                            (store.SessionPreview first.session |> ok)
                            "Fix login then retry"
                            "first ordinary message provides normalized preview"

                        store.Transact(fun transaction ->
                            StoreRecords.execute
                                transaction
                                "UPDATE entries SET payload = NULL WHERE session_id = @session AND kind = 'message';"
                                [ "@session", box (SessionId.toText first.session) ]
                            |> ignore)
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.SessionPreview first.session |> ok)
                            "Fix login then retry"
                            "preview remains in Session after history payload is removed")
                testCase "Sessions use the current record format and require all fields"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let receipt = admit "main" "first" None
                        let current = store.Session receipt.session |> ok |> Option.get

                        let session =
                            { current with
                                title = None
                                preview = None }

                        let encoded = Serialization.encode session
                        Expect.equal (Serialization.decode<Session> encoded) session "None values round-trip as null"

                        let named =
                            { session with
                                title = Some "修复登录"
                                preview = Some "检查验证码" }

                        Expect.equal
                            (Serialization.encode named |> Serialization.decode<Session>)
                            named
                            "populated metadata round-trips"

                        for field in [ "title"; "preview"; "assignment" ] do
                            let json =
                                encoded
                                |> System.Text.Encoding.UTF8.GetString
                                |> JsonNode.Parse
                                |> Option.ofObj
                                |> Option.get
                                |> fun value -> value.AsObject()

                            Expect.isTrue (json.ContainsKey field) "optional values still have explicit fields"
                            Expect.isNull json[field] "None is encoded as null"
                            json.Remove field |> ignore

                            Expect.throwsT<JsonException>
                                (fun () ->
                                    json.ToJsonString()
                                    |> System.Text.Encoding.UTF8.GetBytes
                                    |> Serialization.decode<Session>
                                    |> ignore)
                                "an incomplete record is refused instead of defaulting missing fields")
                testCase "title and preview are searchable and renames invalidate cursors"
                <| fun () ->
                    temporary (fun store _ directory ->
                        let older = admitText store directory "older" "one" "Coffee grinder repair" None
                        let newer = admitText store directory "newer" "two" "Check tests" None

                        let query term =
                            store.ListSessions(true, Some term, None, None, None, 10) |> ok

                        Expect.equal (query "Coffee").sessions.Head.session.id older.session "preview matches"
                        store.SetSessionTitle(newer.session, "Release checklist") |> ok |> ignore
                        Expect.equal (query "Release").sessions.Head.session.id newer.session "title matches"

                        let first = list store None 1
                        store.SetSessionTitle(older.session, "Coffee notes") |> ok |> ignore

                        Expect.isError
                            (store.ListSessions(true, None, None, None, first.continuation, 1))
                            "rename invalidates cursor")
                testCase "attention, active work, and recency determine page order"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let attention = admit "attention" "one" None
                        let active = admit "active" "two" None
                        let idle = admit "idle" "three" (Some "shell")

                        store.ApplyControl(
                            limits,
                            attention.session,
                            "pause",
                            source,
                            SessionControl.Pause,
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let first = list store None 1
                        let second = list store first.continuation 1
                        let third = list store second.continuation 1

                        Expect.equal first.sessions.Head.session.id attention.session "attention comes first"
                        Expect.equal first.sessions.Head.activity "Paused" "attention has an activity summary"
                        Expect.equal second.sessions.Head.session.id active.session "runnable work follows"
                        Expect.equal second.sessions.Head.activity "Ready to respond" "runnable activity is visible"
                        Expect.equal third.sessions.Head.session.id idle.session "idle conversation stays discoverable"
                        Expect.equal third.sessions.Head.activity "Idle" "idle activity is explicit"
                        Expect.isNone third.continuation "last page ends"

                        let other = admit "other" "four" None
                        admit "active" "five" None |> ignore
                        let reordered = list store None 4

                        Expect.equal
                            reordered.sessions[1].session.id
                            active.session
                            "recent activity wins within running"

                        Expect.equal reordered.sessions[2].session.id other.session "older running Session follows")
                testCase "running model call supplies current activity and is prioritized"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let running = admit "running" "one" None
                        let idle = admit "idle" "two" (Some "shell")
                        let session = store.Session running.session |> ok |> Option.get

                        let input =
                            store.PendingInputs running.session
                            |> ok
                            |> List.find (fun value -> value.id = running.entry)

                        let request =
                            { facts =
                                { session = running.session
                                  purpose = ModelPurpose.Respond
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  binding = session.binding
                                  prefix = body "instructions"
                                  prefixDigest = "prefix"
                                  tools = []
                                  inputs = [ running.entry ] }
                              conversation = Transcript.appendInputs [] [ input ]
                              envelopes = [] }

                        store.BeginModelStep(request, Instant 1L) |> ok |> ignore

                        let entries = (list store None 10).sessions
                        Expect.equal entries.Head.session.id running.session "running work comes before idle"
                        Expect.equal entries.Head.activity "Running model request" "active Call identifies the work"
                        Expect.equal entries[1].session.id idle.session "idle Session follows")
                testCase "cursor excludes sessions created after the first page and binds filters"
                <| fun () ->
                    temporary (fun store admit _ ->
                        admit "old" "one" (Some "shell") |> ignore
                        admit "middle" "two" (Some "shell") |> ignore
                        let first = list store None 1
                        admit "new" "three" None |> ignore
                        let next = list store first.continuation 1
                        Expect.equal next.sessions.Head.session.selector "old" "new Session is outside snapshot"
                        Expect.isNone next.continuation "frozen list ends"

                        Expect.isError
                            (store.ListSessions(true, Some "changed", None, None, first.continuation, 1))
                            "changed search cannot reuse cursor")
                testCase "attention filtering runs before paging and binds the cursor"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let older = admit "older" "one" (Some "shell")
                        let newer = admit "newer" "two" (Some "shell")
                        admit "idle" "three" (Some "shell") |> ignore

                        for receipt in [ older; newer ] do
                            store.ApplyControl(
                                limits,
                                receipt.session,
                                "pause-" + receipt.entry.ToString(),
                                source,
                                SessionControl.Pause,
                                Instant 1L
                            )
                            |> ok
                            |> ignore

                        let query cursor only =
                            store.ListSessions(true, None, None, None, cursor, 1, attentionOnly = only)

                        let first = query None true |> ok
                        Expect.equal first.sessions.Length 1 "one matching row per page"
                        Expect.equal first.sessions.Head.session.id newer.session "recent attention first"
                        Expect.isSome first.continuation "older attention remains"
                        let next = query first.continuation true |> ok
                        Expect.equal next.sessions.Head.session.id older.session "complete attention set is paged"
                        Expect.isNone next.continuation "idle row never enters result"
                        Expect.isError (query first.continuation false) "attention filter belongs to cursor identity"

                        store.ApplyControl(limits, older.session, "resume", source, SessionControl.Resume, Instant 2L)
                        |> ok
                        |> ignore

                        Expect.isError (query first.continuation true) "resolved attention invalidates remaining pages")
                testCase "changed priority invalidates a cursor instead of skipping a Session"
                <| fun () ->
                    temporary (fun store admit _ ->
                        let older = admit "older" "one" None
                        let newer = admit "newer" "two" None
                        let first = list store None 1
                        Expect.equal first.sessions.Head.session.id newer.session "newer runnable work leads"

                        store.ApplyControl(limits, older.session, "pause", source, SessionControl.Pause, Instant 1L)
                        |> ok
                        |> ignore

                        let changed = store.ListSessions(true, None, None, None, first.continuation, 1)

                        Expect.isError changed "priority change requires a refreshed list") ] ]
