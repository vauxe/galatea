namespace Galatea.Core

open System
open Expecto

[<AutoOpen>]
module internal CoreFixture =
    let ok =
        function
        | Ok value -> value
        | Error error -> failtestf "%A" error

    let coreLimits =
        { maxParts = 8
          maxInlineUtf8Bytes = 1024L
          maxReferencedBytes = 4096L
          maxPreviewUtf8Bytes = 256L }

    let exact value = ExactText.tryCreate 4096L value |> ok

    let body value =
        AgentContent.tryCreate coreLimits [ ContentPart.Text(exact value) ] |> ok

    let owner = InputSource.User

    let tool id name args =
        { providerCallId = id
          name = name
          arguments = exact args }

    let sumDecl =
        { name = "sum"
          description = "sum numbers"
          inputSchema = exact "{}"
          contractKey = "sum-v1" }

    let response items =
        { items = items
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.Natural
          usage = ModelUsage.unknown }

module DomainTests =
    let private expectContentError expected result =
        match result with
        | Error actual -> Expect.equal actual expected "the content error identifies the failed invariant"
        | Ok _ -> failtestf "expected content error %A" expected

    let private limits: ContentLimits =
        { maxParts = 2
          maxInlineUtf8Bytes = 6L
          maxReferencedBytes = 10L
          maxPreviewUtf8Bytes = 3L }

    let private textPart value =
        ExactText.tryCreate 6L value |> ok |> ContentPart.Text

    let private contentRef byteLength preview =
        let digest = ContentDigest.compute (Utf8.encode "exact bytes")
        let previewText = preview |> Option.map (ExactText.tryCreate 64L >> ok)

        ExactContentRef.tryCreate digest "application/octet-stream" byteLength previewText
        |> ok

    let tests =
        testList
            "Galatea.Core.DomainTests"
            [ testList
                  "unit"
                  [ testCase "control state names its stop request and cancellation boundary" (fun () ->
                        let stopped =
                            { ControlState.initial with
                                stop = StopState.Stopped
                                cancelledThrough = 7L }

                        Expect.isTrue (ControlState.permitsDispatch ControlState.initial) "a clear Session dispatches"
                        Expect.isFalse (ControlState.permitsDispatch stopped) "a stop request holds dispatch"

                        Expect.equal
                            (ControlState.boundary stopped)
                            (CancelBoundary.Through 7L)
                            "stop keeps its position"

                        Expect.isTrue (ControlState.cancels 7L stopped) "work at the boundary is cancelled"
                        Expect.isFalse (ControlState.cancels 8L stopped) "later work remains authorized"

                        for final in [ StopState.Revoked; StopState.Ended ] do
                            let controls = { stopped with stop = final }

                            Expect.equal
                                (ControlState.boundary controls)
                                CancelBoundary.Everything
                                "every Call is cancelled"

                            Expect.isTrue (ControlState.cancels Int64.MaxValue controls) "no later work survives"

                        Expect.equal (ControlState.clearStop stopped).stop StopState.Clear "Resume clears a stop"

                        Expect.equal
                            (ControlState.clearStop { stopped with stop = StopState.Ended }).stop
                            StopState.Ended
                            "an ended Session stays ended"

                        let paused =
                            { ControlState.initial with
                                paused = true }

                        Expect.isFalse (ControlState.permitsDispatch paused) "a manual pause holds dispatch"

                        Expect.isFalse
                            (ControlState.permitsDispatch
                                { ControlState.initial with
                                    budgetPaused = true })
                            "a budget pause holds dispatch")
                    testCase "record identities cannot be parsed as another record kind" (fun () ->
                        let session = SessionId.derive [ "a"; "bc" ] |> ok

                        Expect.notEqual
                            session
                            (SessionId.derive [ "ab"; "c" ] |> ok)
                            "framed identity material is unambiguous"

                        Expect.isError (CallId.tryParse (SessionId.toText session)) "record kinds remain distinct")
                    testCase "errors format as readable text" (fun () ->
                        Expect.equal
                            (sprintf "%A" (ContentError.LimitExceeded ContentLimit.InlineUtf8Bytes))
                            "Content exceeds the inline text size limit."
                            "content errors describe the exceeded limit"

                        Expect.equal
                            (sprintf "%A" (Error IdentityError.InvalidFormat: Result<unit, IdentityError>))
                            "Error The identity has an invalid format."
                            "identity errors stay readable inside results")
                    testCase "UTC instants accept exact timestamps and reject ambiguous dates" (fun () ->
                        for value, expected in
                            [ "1970-01-01T00:00:00Z", 0L
                              "1970-01-01T00:00:00.1234567Z", 123L
                              "1969-12-31T23:59:59Z", -1000L
                              "2000-02-29T12:30:00Z", 951827400000L ] do
                            Expect.equal
                                (Instant.tryParseUtc value)
                                (Ok(Instant expected))
                                "UTC milliseconds are preserved"

                        for value in
                            [ ""
                              "01/02/2030 03:04:05Z"
                              "January 2, 2030 03:04:05Z"
                              "2030-01-02 03:04:05Z"
                              "2030-01-02T03:04:05+00:00"
                              "2030-01-02T03:04Z"
                              "2030-01-02T03:04:05"
                              "2030-02-29T03:04:05Z" ] do
                            Expect.isError (Instant.tryParseUtc value) ("invalid UTC instant: " + value))
                    testCase "content digests use canonical lower-case SHA-256" (fun () ->
                        let digest = ContentDigest.compute (Utf8.encode "hello") |> ContentDigest.toText

                        Expect.equal
                            digest
                            "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"
                            "the digest identifies the exact bytes"

                        Expect.isOk (ContentDigest.tryParse digest) "the canonical representation parses"

                        expectContentError
                            ContentError.InvalidDigest
                            (ContentDigest.tryParse (digest.ToUpperInvariant())))
                    testCase "exact content references reject malformed metadata" (fun () ->
                        let digest = ContentDigest.compute [| 0uy |]
                        expectContentError ContentError.InvalidMediaType (ExactContentRef.tryCreate digest "" 1L None)

                        expectContentError
                            ContentError.NegativeByteLength
                            (ExactContentRef.tryCreate digest "application/octet-stream" -1L None)

                        expectContentError ContentError.MissingText (ExactText.tryCreate 10L null)

                        expectContentError
                            ContentError.InvalidText
                            (ExactText.tryCreate 10L (System.String(char 0xD800, 1)))

                        Expect.isOk (ExactText.tryCreate 3L "界") "text accepts its exact UTF-8 byte boundary"

                        expectContentError
                            (ContentError.LimitExceeded ContentLimit.TextUtf8Bytes)
                            (ExactText.tryCreate 2L "界")

                        expectContentError
                            (ContentError.InvalidLimit ContentLimit.TextUtf8Bytes)
                            (ExactText.tryCreate -1L ""))
                    testCase "content validation bounds part count and inline UTF-8 bytes" (fun () ->
                        let one, threeBytes, sixBytes = textPart "a", textPart "界", textPart "界界"

                        expectContentError
                            (ContentError.LimitExceeded ContentLimit.Parts)
                            (AgentContent.tryCreate limits [ sixBytes; one; one ])

                        Expect.isOk
                            (AgentContent.tryCreate limits [ sixBytes ])
                            "the exact inline UTF-8 boundary is accepted"

                        expectContentError
                            (ContentError.LimitExceeded ContentLimit.InlineUtf8Bytes)
                            (AgentContent.tryCreate limits [ sixBytes; threeBytes ]))
                    testCase "content validation bounds referenced bytes and previews" (fun () ->
                        Expect.isOk
                            (AgentContent.tryCreate limits [ ContentPart.Reference(contentRef 10L (Some "界")) ])
                            "the exact reference and preview boundaries are accepted"

                        expectContentError
                            (ContentError.LimitExceeded ContentLimit.ReferencedBytes)
                            (AgentContent.tryCreate limits [ ContentPart.Reference(contentRef 11L None) ])

                        expectContentError
                            (ContentError.LimitExceeded ContentLimit.PreviewUtf8Bytes)
                            (AgentContent.tryCreate limits [ ContentPart.Reference(contentRef 1L (Some "test")) ]))
                    testCase "content descriptions warn only when they contain a preview" (fun () ->
                        let reference = contentRef 10L None
                        let header = ExactContentRef.describe reference

                        Expect.stringContains
                            header
                            (ContentDigest.toText (ExactContentRef.digest reference))
                            "digest remains usable"

                        Expect.stringContains header "10 bytes; application/octet-stream" "source metadata is retained"
                        Expect.isFalse (header.Contains "Preview") "absent previews need no warning"

                        Expect.equal
                            (contentRef 10L (Some "") |> ExactContentRef.describe)
                            header
                            "empty previews add no noise"

                        Expect.equal
                            (contentRef 10L (Some "excerpt") |> ExactContentRef.describe)
                            (header + "\nPreview may be incomplete.\nexcerpt")
                            "actual previews retain their qualification")
                    testCase "content validation rejects invalid limits" (fun () ->
                        let allNegative =
                            { maxParts = -1
                              maxInlineUtf8Bytes = -1L
                              maxReferencedBytes = -1L
                              maxPreviewUtf8Bytes = -1L }

                        expectContentError ContentError.EmptyContent (AgentContent.tryCreate allNegative [])

                        for invalid, limit in
                            [ { limits with maxParts = -1 }, ContentLimit.Parts
                              { limits with maxInlineUtf8Bytes = -1L }, ContentLimit.InlineUtf8Bytes
                              { limits with maxReferencedBytes = -1L }, ContentLimit.ReferencedBytes
                              { limits with
                                  maxPreviewUtf8Bytes = -1L },
                              ContentLimit.PreviewUtf8Bytes ] do
                            expectContentError (ContentError.InvalidLimit limit) (ContentPart.validateAll invalid [])) ] ]
