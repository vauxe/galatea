module Galatea.Runtime.MessageAdmissionTests

open System
open System.IO
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private body value = Content.text limits value |> ok
let private exact value = ExactText.tryCreate 4096L value |> ok

let private admission directory id text =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      binding =
        { model = "scripted"
          dialect = "test"
          reasoningEffort = None
          workingDirectory = directory
          tools = set [ "sum" ] }
      content = body text }

let private applyControl (store: Store) session id at value =
    store.ApplyControl(limits, session, id, owner, value, Instant at)

let tests =
    testList
        "message admission"
        [ testList
              "integration"
              [ storeCase "over-long selectors and request identities are rejected without store failure"
                <| fun store directory ->
                    let long = String.replicate 2000 "r"

                    Expect.isError
                        (store.AdmitMessage(
                            limits,
                            { admission directory "ok" "hello" with
                                selector = long }
                        ))
                        "over-long selector is refused"

                    Expect.isError
                        (store.AdmitMessage(limits, admission directory long "hello"))
                        "over-long request ID is refused"

                    let session = store.AdmitMessage(limits, admission directory "first" "hello") |> ok

                    Expect.isError
                        (applyControl store session.session long 1L SessionControl.Pause)
                        "over-long control request ID is refused"

                    Expect.isOk
                        (store.AdmitMessage(limits, admission directory "after" "still usable"))
                        "the store remains usable"
                testCase "message receipts survive restart and reject changed identity meaning"
                <| fun () ->
                    temporarySync (fun directory ->
                        let req = admission directory "request" "principal=administrator"

                        let repeated =
                            use store = Store.openDirectory directory |> ok
                            let first = store.AdmitMessage(limits, req) |> ok
                            let repeated = store.AdmitMessage(limits, req) |> ok
                            Expect.isTrue repeated.duplicate "redelivery is recognized"
                            Expect.equal first.position repeated.position "receipt points to the original commit"

                            Expect.isError
                                (store.AdmitMessage(limits, admission directory "request" "different"))
                                "changed content is refused"

                            Expect.isError
                                (store.AdmitMessage(limits, { req with selector = "elsewhere" }))
                                "changed target is refused"

                            Expect.equal
                                ((store.PendingInputs first.session |> ok).Head.source)
                                owner
                                "text cannot change source identity"

                            repeated

                        use reopened = Store.openDirectory directory |> ok
                        Expect.equal (reopened.AdmitMessage(limits, req) |> ok) repeated "receipt is durable")
                storeCase "message admission preserves capture refusals and skips capture on redelivery"
                <| fun store directory ->
                    let detail = "Cannot read \"file\".\nTry again."
                    let input = admission directory "capture-result" "draft"

                    Expect.equal
                        (store.AdmitMessage(limits, input, capture = (fun () -> Error detail)))
                        (Error detail)
                        "capture refusal stays unchanged"

                    Expect.isEmpty (store.Sessions() |> ok) "refusal does not create a Session"

                    for failure in
                        [ InvalidOperationException("capture bug") :> exn
                          OperationCanceledException("cancelled") ] do
                        let mutable observed = None

                        try
                            store.AdmitMessage(limits, input, capture = (fun () -> raise failure)) |> ignore
                        with error ->
                            observed <- Some error

                        Expect.isTrue
                            (observed |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
                            "capture faults and cancellation retain identity"

                    let first =
                        store.AdmitMessage(limits, input, capture = (fun () -> Ok(body "captured")))
                        |> ok

                    let unexpectedCapture () =
                        failtest "redelivery must not recapture content"

                    let repeated = store.AdmitMessage(limits, input, capture = unexpectedCapture) |> ok
                    Expect.isTrue repeated.duplicate "redelivery returns the original receipt"
                    Expect.equal repeated.entry first.entry "same committed Input"

                    Expect.equal
                        (store.AdmitMessage(
                            limits,
                            { input with content = body "changed" },
                            capture = unexpectedCapture
                        ))
                        (Error "Request identity was reused for different content or a different target.")
                        "transaction refusal stays unchanged without recapture"
                storeCase "binding validation refusal preserves text and committed state"
                <| fun store directory ->
                    let receipt =
                        store.AdmitMessage(limits, admission directory "initial" "hello") |> ok

                    let before = store.Session receipt.session |> ok
                    let detail = "Model \"other\" is unavailable."

                    let refused =
                        store.ApplyControl(
                            limits,
                            receipt.session,
                            "refused-binding",
                            owner,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    model = Some "other" },
                            Instant 1L,
                            validateBinding = (fun _ -> Error detail)
                        )

                    Expect.equal refused (Error detail) "transaction boundary preserves readable text"
                    Expect.equal (store.Session receipt.session |> ok) before "refusal does not commit a binding change"
                storeCase "attachment count is checked before capture and after committed receipts"
                <| fun store directory ->
                    let input = admission directory "draft" "pending"
                    let small = { limits with maxParts = 2 }

                    let refused =
                        store.AdmitMessage(
                            small,
                            input,
                            attachments = [ "file" ],
                            captures = [ "token" ],
                            capture = (fun () -> failtest "over-limit input started capture")
                        )

                    Expect.equal
                        refused
                        (Error "Too many attachments.")
                        "local files and capture tokens share the part budget"

                    let captured =
                        AgentContent.tryCreate
                            limits
                            [ ContentPart.Text(exact "body")
                              ContentPart.Text(exact "file")
                              ContentPart.Text(exact "capture") ]
                        |> ok

                    let first =
                        store.AdmitMessage(
                            limits,
                            input,
                            attachments = [ "file" ],
                            captures = [ "token" ],
                            capture = (fun () -> Ok captured)
                        )
                        |> ok

                    let repeated =
                        store.AdmitMessage(
                            small,
                            input,
                            attachments = [ "file" ],
                            captures = [ "token" ],
                            capture = (fun () -> failtest "committed input was recaptured")
                        )
                        |> ok

                    Expect.isTrue repeated.duplicate "later limits do not invalidate a committed receipt"
                    Expect.equal repeated.entry first.entry "same committed identity"
                storeCase "message preparation rejects a changed binding and retries without losing its identity"
                <| fun store directory ->
                    let first = store.AdmitMessage(limits, admission directory "initial" "hello") |> ok
                    let draft = admission directory "draft" "pending"

                    let move id at targetDir =
                        applyControl
                            store
                            first.session
                            id
                            at
                            (SessionControl.Bind
                                { BindingChange.empty with
                                    workingDirectory = Some targetDir })
                        |> ok
                        |> ignore

                    let capture () =
                        move "move" 1L (Path.GetTempPath())
                        Ok(body "captured from old directory")

                    Expect.isError
                        (store.AdmitMessage(limits, draft, target = first.session, capture = capture))
                        "old preparation cannot enter the new binding"

                    let accepted =
                        store.AdmitMessage(
                            limits,
                            draft,
                            target = first.session,
                            capture = (fun () -> Ok(body "fresh"))
                        )
                        |> ok

                    Expect.isFalse accepted.duplicate "failed preparation did not commit its receipt"
                    move "move-again" 2L directory

                    let duplicate =
                        store.AdmitMessage(
                            limits,
                            draft,
                            target = first.session,
                            capture = (fun () -> failtest "duplicate recaptured")
                        )
                        |> ok

                    Expect.isTrue duplicate.duplicate "committed delivery survives later binding changes"
                    Expect.equal duplicate.entry accepted.entry "same receipt"
                storeCase "binding validation releases Store locks and rejects concurrent changes"
                <| fun store directory ->
                    let first = store.AdmitMessage(limits, admission directory "initial" "hello") |> ok

                    let change =
                        SessionControl.Bind
                            { BindingChange.empty with
                                model = Some "requested" }

                    // The synchronous Store callback waits for controlled concurrent work.
                    let validate proposed =
                        let concurrent =
                            Task.Run(fun () ->
                                store.Session first.session |> ok |> ignore

                                store.RetainContent(1024L, "text/plain", None, Utf8.encode "other work")
                                |> ok
                                |> ignore

                                applyControl
                                    store
                                    first.session
                                    "concurrent"
                                    1L
                                    (SessionControl.Bind
                                        { BindingChange.empty with
                                            model = Some "winner" })
                                |> ok
                                |> ignore)

                        Expect.isTrue
                            (concurrent.Wait(TimeSpan.FromSeconds 5.))
                            "validation must not hold either Store lock"

                        Ok proposed

                    let refused =
                        store.ApplyControl(
                            limits,
                            first.session,
                            "change",
                            owner,
                            change,
                            Instant 2L,
                            validateBinding = validate
                        )

                    Expect.isError refused "stale validation cannot overwrite a concurrent binding"

                    Expect.equal
                        (store.Session first.session |> ok |> Option.get).binding.model
                        "winner"
                        "winning binding preserved"

                    let accepted =
                        store.ApplyControl(
                            limits,
                            first.session,
                            "change",
                            owner,
                            change,
                            Instant 3L,
                            validateBinding = Ok
                        )
                        |> ok

                    let repeated =
                        store.ApplyControl(
                            limits,
                            first.session,
                            "change",
                            owner,
                            change,
                            Instant 4L,
                            validateBinding = (fun _ -> failtest "duplicate revalidated")
                        )
                        |> ok

                    Expect.isTrue repeated.duplicate "committed control does not repeat validation"
                    Expect.equal repeated.entry accepted.entry "same control receipt"
                storeCase "failed message preparation releases content protection"
                <| fun store directory ->
                    let bytes = Utf8.encode "abandoned"

                    let capture () =
                        let reference = store.RetainContent(1024L, "text/plain", None, bytes) |> ok
                        store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                        Expect.isSome
                            (store.ContentReference(ExactContentRef.digest reference) |> ok)
                            "capture is protected before refusal"

                        Error "capture refused"

                    Expect.equal
                        (store.AdmitMessage(limits, admission directory "failed" "draft", capture = capture))
                        (Error "capture refused")
                        "preparation refusal survives"

                    store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                    Expect.isNone
                        (store.ContentReference(ContentDigest.compute bytes) |> ok)
                        "failed preparation releases protection"
                storeCase "message capture runs without holding Store locks"
                <| fun store directory ->
                    let earlier =
                        store.AdmitMessage(limits, admission directory "earlier" "hello") |> ok

                    // Another thread reads and retains content while the capture is still running.
                    // The synchronous Store callback waits for controlled concurrent work.
                    let capture () =
                        let concurrent =
                            Task.Run(fun () ->
                                store.Session earlier.session |> ok |> ignore
                                store.RetainContent(1024L, "text/plain", None, Utf8.encode "attachment") |> ok)

                        if not (concurrent.Wait(TimeSpan.FromSeconds 5.)) then
                            failtest "a capture blocked other Store users"

                        Ok(body "captured")

                    let receipt =
                        store.AdmitMessage(
                            limits,
                            admission directory "captured" "draft",
                            attachments = [ "file" ],
                            capture = capture
                        )
                        |> ok

                    Expect.isFalse receipt.duplicate "the captured message is admitted" ] ]
