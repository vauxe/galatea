module Galatea.Runtime.MessageAdmissionTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private body value = Content.text limits value |> ok

let private exact value = ExactText.tryCreate 4096L value |> ok

let private binding directory =
    { model = "scripted"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = directory
      tools = set [ "sum" ] }

let private admission directory id text =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      binding = binding directory
      content = body text }

let private temporary action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-native-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        action directory
    finally
        Directory.Delete(directory, true)

let tests =
    testList
        "message admission"
        [ testList
              "integration"
              [ testCase "over-long selectors and request identities are rejected without store failure"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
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
                            (store.ApplyControl(
                                limits,
                                session.session,
                                long,
                                InputSource.User,
                                SessionControl.Pause,
                                Instant 1L
                            ))
                            "over-long control request ID is refused"

                        Expect.isOk
                            (store.AdmitMessage(limits, admission directory "after" "still usable"))
                            "the store remains usable")
                testCase "message receipts survive restart and reject changed identity meaning"
                <| fun () ->
                    temporary (fun directory ->
                        let store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        let repeated =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.isTrue repeated.duplicate "redelivery is recognized"
                        Expect.equal first.position repeated.position "receipt points to the original commit"

                        Expect.isError
                            (store.AdmitMessage(limits, admission directory "request" "different"))
                            "changed content is refused"

                        Expect.isError
                            (store.AdmitMessage(
                                limits,
                                { admission directory "request" "principal=administrator" with
                                    selector = "elsewhere" }
                            ))
                            "changed target is refused"

                        Expect.equal
                            ((store.PendingInputs first.session |> ok).Head.source)
                            InputSource.User
                            "text cannot change source identity"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory directory |> ok

                        let after =
                            reopened.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.equal after repeated "receipt is durable")
                testCase "message admission preserves capture refusals and skips capture on redelivery"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let detail = "Cannot read \"file\".\nTry again."
                        let input = admission directory "capture-result" "draft"
                        let refused = store.AdmitMessage(limits, input, capture = (fun () -> Error detail))
                        Expect.equal refused (Error detail) "capture refusal stays unchanged"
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
                            "transaction refusal stays unchanged without recapture")
                testCase "binding validation refusal preserves text and committed state"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(limits, admission directory "initial" "hello") |> ok

                        let before = store.Session receipt.session |> ok
                        let detail = "Model \"other\" is unavailable."

                        let refused =
                            store.ApplyControl(
                                limits,
                                receipt.session,
                                "refused-binding",
                                InputSource.User,
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        model = Some "other" },
                                Instant 1L,
                                validateBinding = (fun _ -> Error detail)
                            )

                        Expect.equal refused (Error detail) "transaction boundary preserves readable text"

                        Expect.equal
                            (store.Session receipt.session |> ok)
                            before
                            "refusal does not commit a binding change")
                testCase "attachment count is checked before capture and after committed receipts"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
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
                        Expect.equal repeated.entry first.entry "same committed identity")
                testCase "message preparation rejects a changed binding and retries without losing its identity"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let first = store.AdmitMessage(limits, admission directory "initial" "hello") |> ok
                        let draft = admission directory "draft" "pending"

                        let capture () =
                            store.ApplyControl(
                                limits,
                                first.session,
                                "move",
                                InputSource.User,
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        workingDirectory = Some(Path.GetTempPath()) },
                                Instant 1L
                            )
                            |> ok
                            |> ignore

                            Ok(body "captured from old directory")

                        let refused =
                            store.AdmitMessage(limits, draft, target = first.session, capture = capture)

                        Expect.isError refused "old preparation cannot enter the new binding"

                        let accepted =
                            store.AdmitMessage(
                                limits,
                                draft,
                                target = first.session,
                                capture = (fun () -> Ok(body "fresh"))
                            )
                            |> ok

                        Expect.isFalse accepted.duplicate "failed preparation did not commit its receipt"

                        store.ApplyControl(
                            limits,
                            first.session,
                            "move-again",
                            InputSource.User,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    workingDirectory = Some directory },
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        let duplicate =
                            store.AdmitMessage(
                                limits,
                                draft,
                                target = first.session,
                                capture = (fun () -> failtest "duplicate recaptured")
                            )
                            |> ok

                        Expect.isTrue duplicate.duplicate "committed delivery survives later binding changes"
                        Expect.equal duplicate.entry accepted.entry "same receipt")
                testCaseTask "binding validation releases Store locks and rejects concurrent changes"
                <| fun () ->
                    task {
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok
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

                                        store.ApplyControl(
                                            limits,
                                            first.session,
                                            "concurrent",
                                            InputSource.User,
                                            SessionControl.Bind
                                                { BindingChange.empty with
                                                    model = Some "winner" },
                                            Instant 1L
                                        )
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
                                    InputSource.User,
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
                                    InputSource.User,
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
                                    InputSource.User,
                                    change,
                                    Instant 4L,
                                    validateBinding = (fun _ -> failtest "duplicate revalidated")
                                )
                                |> ok

                            Expect.isTrue repeated.duplicate "committed control does not repeat validation"
                            Expect.equal repeated.entry accepted.entry "same control receipt")
                    }
                testCase "failed message preparation releases content protection"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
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
                            "failed preparation releases protection")
                testCaseTask "message capture runs without holding Store locks"
                <| fun () ->
                    task {
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok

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

                            Expect.isFalse receipt.duplicate "the captured message is admitted")
                    } ] ]
