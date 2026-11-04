module Galatea.Core.DomainTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid target value: %A" error

let private expectContentError expected result =
    match result with
    | Error actual -> Expect.equal actual expected "the content error identifies the failed invariant"
    | Ok _ -> failtestf "expected content error %A" expected

let private limits: ContentLimits =
    { maxParts = 2
      maxInlineUtf8Bytes = 6L
      maxReferencedBytes = 10L
      maxPreviewUtf8Bytes = 3L }

let private contentRef byteLength preview =
    let digest = ContentDigest.compute (Utf8.encode "exact bytes")

    let previewText = preview |> Option.map (ExactText.tryCreate 64L >> requireOk)

    ExactContentRef.tryCreate digest "application/octet-stream" byteLength previewText
    |> requireOk

let ``content digests use canonical lower-case SHA-256`` () =
    let digest = ContentDigest.compute (Utf8.encode "hello") |> ContentDigest.toText

    Expect.equal
        digest
        "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"
        "the digest identifies the exact bytes"

    Expect.isOk (ContentDigest.tryParse digest) "the canonical representation parses"
    expectContentError ContentError.InvalidDigest (ContentDigest.tryParse (digest.ToUpperInvariant()))

let ``exact content references reject malformed metadata`` () =
    let digest = ContentDigest.compute [| 0uy |]

    expectContentError ContentError.InvalidMediaType (ExactContentRef.tryCreate digest "" 1L None)

    expectContentError
        ContentError.NegativeByteLength
        (ExactContentRef.tryCreate digest "application/octet-stream" -1L None)

    expectContentError ContentError.MissingText (ExactText.tryCreate 10L null)

    expectContentError ContentError.InvalidText (ExactText.tryCreate 10L (System.String(char 0xD800, 1)))

    Expect.isOk (ExactText.tryCreate 3L "界") "text accepts its exact UTF-8 byte boundary"

    expectContentError (ContentError.LimitExceeded ContentLimit.TextUtf8Bytes) (ExactText.tryCreate 2L "界")

    expectContentError (ContentError.InvalidLimit ContentLimit.TextUtf8Bytes) (ExactText.tryCreate -1L "")

let ``content validation bounds part count and inline UTF-8 bytes`` () =
    let one = ExactText.tryCreate 6L "a" |> requireOk |> ContentPart.Text
    let threeBytes = ExactText.tryCreate 6L "界" |> requireOk |> ContentPart.Text
    let sixBytes = ExactText.tryCreate 6L "界界" |> requireOk |> ContentPart.Text

    expectContentError
        (ContentError.LimitExceeded ContentLimit.Parts)
        (AgentContent.tryCreate limits [ sixBytes; one; one ])

    Expect.isOk (AgentContent.tryCreate limits [ sixBytes ]) "the exact inline UTF-8 boundary is accepted"

    expectContentError
        (ContentError.LimitExceeded ContentLimit.InlineUtf8Bytes)
        (AgentContent.tryCreate limits [ sixBytes; threeBytes ])

let ``content validation bounds referenced bytes and previews`` () =
    let tenBytes = contentRef 10L (Some "界") |> ContentPart.Reference
    let elevenBytes = contentRef 11L None |> ContentPart.Reference
    let longPreview = contentRef 1L (Some "test") |> ContentPart.Reference

    Expect.isOk (AgentContent.tryCreate limits [ tenBytes ]) "the exact reference and preview boundaries are accepted"

    expectContentError
        (ContentError.LimitExceeded ContentLimit.ReferencedBytes)
        (AgentContent.tryCreate limits [ elevenBytes ])

    expectContentError
        (ContentError.LimitExceeded ContentLimit.PreviewUtf8Bytes)
        (AgentContent.tryCreate limits [ longPreview ])

let ``content validation rejects invalid limits`` () =
    let invalid =
        { limits with
            maxParts = -1
            maxInlineUtf8Bytes = -1L
            maxReferencedBytes = -1L
            maxPreviewUtf8Bytes = -1L }

    expectContentError ContentError.EmptyContent (AgentContent.tryCreate invalid [])

    let invalidConfigurations =
        [ { limits with maxParts = -1 }, ContentLimit.Parts
          { limits with maxInlineUtf8Bytes = -1L }, ContentLimit.InlineUtf8Bytes
          { limits with maxReferencedBytes = -1L }, ContentLimit.ReferencedBytes
          { limits with
              maxPreviewUtf8Bytes = -1L },
          ContentLimit.PreviewUtf8Bytes ]

    for invalid, limit in invalidConfigurations do
        expectContentError (ContentError.InvalidLimit limit) (ContentPart.validateAll invalid [])

let ``UTC instants accept exact timestamps and reject ambiguous dates`` () =
    for value, expected in
        [ "1970-01-01T00:00:00Z", 0L
          "1970-01-01T00:00:00.1234567Z", 123L
          "1969-12-31T23:59:59Z", -1000L
          "2000-02-29T12:30:00Z", 951827400000L ] do
        Expect.equal (Instant.tryParseUtc value) (Ok(Instant expected)) "UTC milliseconds are preserved"

    for value in
        [ ""
          "01/02/2030 03:04:05Z"
          "January 2, 2030 03:04:05Z"
          "2030-01-02 03:04:05Z"
          "2030-01-02T03:04:05+00:00"
          "2030-01-02T03:04Z"
          "2030-01-02T03:04:05"
          "2030-02-29T03:04:05Z" ] do
        Expect.isError (Instant.tryParseUtc value) ("invalid UTC instant: " + value)

let ``errors format as readable text`` () =
    Expect.equal
        (sprintf "%A" (ContentError.LimitExceeded ContentLimit.InlineUtf8Bytes))
        "Content exceeds the inline text size limit."
        "content errors describe the exceeded limit"

    Expect.equal
        (sprintf "%A" (Error IdentityError.InvalidFormat: Result<unit, IdentityError>))
        "Error The identity has an invalid format."
        "identity errors stay readable inside results"

let tests =
    testList
        "Galatea.Core.DomainTests"
        [ testList
              "unit"
              [ testCase "record identities cannot be parsed as another record kind"
                <| fun () ->
                    let session = SessionId.derive [ "a"; "bc" ] |> requireOk

                    Expect.notEqual
                        session
                        (SessionId.derive [ "ab"; "c" ] |> requireOk)
                        "framed identity material is unambiguous"

                    Expect.isError (CallId.tryParse (SessionId.toText session)) "record kinds remain distinct"
                testCase "errors format as readable text" ``errors format as readable text``
                testCase
                    "UTC instants accept exact timestamps and reject ambiguous dates"
                    ``UTC instants accept exact timestamps and reject ambiguous dates``
                testCase
                    "content digests use canonical lower-case SHA-256"
                    ``content digests use canonical lower-case SHA-256``
                testCase
                    "exact content references reject malformed metadata"
                    ``exact content references reject malformed metadata``
                testCase
                    "content validation bounds part count and inline UTF-8 bytes"
                    ``content validation bounds part count and inline UTF-8 bytes``
                testCase
                    "content validation bounds referenced bytes and previews"
                    ``content validation bounds referenced bytes and previews``
                testCase "content descriptions warn only when they contain a preview"
                <| fun () ->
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
                        "actual previews retain their qualification"
                testCase "content validation rejects invalid limits" ``content validation rejects invalid limits`` ] ]
