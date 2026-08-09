module Galatea.Core.DomainTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid target value: %A" error

let private eventId = EventId.derive [ "event-seed" ] |> requireOk
let private threadId = ThreadId.derive [ "thread-seed" ] |> requireOk
let private source = EventSource.tryCreate "stdin" "terminal" None |> requireOk

let private limits: ContentLimits =
    { maxParts = 2
      maxInlineUtf8Bytes = 6L
      maxReferencedBytes = 10L
      maxPreviewUtf8Bytes = 3L }

let private contentRef byteLength preview =
    let digest = ContentDigest.compute 64L (Utf8.encode "exact bytes") |> requireOk

    let previewText = preview |> Option.map (ExactText.tryCreate 64L >> requireOk)

    ExactContentRef.tryCreate digest "application/octet-stream" byteLength previewText
    |> requireOk

let ``content digests use canonical lower-case SHA-256`` () =
    let digest =
        ContentDigest.compute 5L (Utf8.encode "hello")
        |> requireOk
        |> ContentDigest.toText

    Expect.equal
        digest
        "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"
        "the digest identifies the exact bytes"

    Expect.isOk (ContentDigest.tryParse digest) "the canonical representation parses"
    Expect.isError (ContentDigest.tryParse (digest.ToUpperInvariant())) "uppercase is not canonical"
    Expect.isError (ContentDigest.compute 4L (Utf8.encode "hello")) "hashing respects its byte limit"
    Expect.isError (ContentDigest.compute -1L [||]) "a negative hashing limit fails closed"

let ``exact content references reject malformed metadata`` () =
    let digest = ContentDigest.compute 1L [| 0uy |] |> requireOk

    Expect.isError (ExactContentRef.tryCreate digest "" 1L None) "a content reference requires a media type"

    Expect.isError
        (ExactContentRef.tryCreate digest "application/octet-stream" -1L None)
        "a content reference cannot have a negative length"

    Expect.isError (ExactText.tryCreate 10L null) "null is not exact text"

    Expect.isError (ExactText.tryCreate 10L (System.String(char 0xD800, 1))) "text must encode as strict UTF-8"

    Expect.isOk (ExactText.tryCreate 3L "界") "text accepts its exact UTF-8 byte boundary"
    Expect.isError (ExactText.tryCreate 2L "界") "text rejects an oversized UTF-8 value"
    Expect.isError (ExactText.tryCreate -1L "") "a negative text limit fails closed"

let ``event admission preserves runtime identity thread source and kind`` () =
    let claimedSource =
        ExactText.tryCreate 64L "adapter=admin; channel=root"
        |> requireOk
        |> AgentContent.Text

    let attributionLimits = { limits with maxInlineUtf8Bytes = 64L }

    let admitted =
        AgentEvent.tryAdmit attributionLimits eventId threadId source EventKind.Input [ claimedSource ]
        |> requireOk

    Expect.equal (AgentEvent.id admitted) eventId "the runtime-provided event identity is retained"
    Expect.equal (AgentEvent.thread admitted) threadId "every event belongs to one thread"
    Expect.equal (AgentEvent.source admitted) source "content cannot replace runtime attribution"
    Expect.equal (AgentEvent.kind admitted) EventKind.Input "the admitted occurrence kind is explicit"

let ``event admission bounds part count and inline UTF-8 bytes`` () =
    let one = ExactText.tryCreate 6L "a" |> requireOk |> AgentContent.Text
    let threeBytes = ExactText.tryCreate 6L "界" |> requireOk |> AgentContent.Text
    let sixBytes = ExactText.tryCreate 6L "界界" |> requireOk |> AgentContent.Text

    Expect.isError
        (AgentEvent.tryAdmit limits eventId threadId source EventKind.Input [ one; one; one ])
        "the content part count is finite"

    Expect.isOk
        (AgentEvent.tryAdmit limits eventId threadId source EventKind.Input [ sixBytes ])
        "the exact inline UTF-8 boundary is accepted"

    Expect.isError
        (AgentEvent.tryAdmit limits eventId threadId source EventKind.Input [ sixBytes; threeBytes ])
        "inline text is measured in aggregate UTF-8 bytes"

let ``event admission bounds referenced bytes and previews`` () =
    let tenBytes = contentRef 10L (Some "界") |> AgentContent.Reference
    let elevenBytes = contentRef 11L None |> AgentContent.Reference
    let longPreview = contentRef 1L (Some "test") |> AgentContent.Reference

    Expect.isOk
        (AgentEvent.tryAdmit limits eventId threadId source EventKind.Input [ tenBytes ])
        "the exact reference and preview boundaries are accepted"

    Expect.isError
        (AgentEvent.tryAdmit limits eventId threadId source EventKind.Input [ elevenBytes ])
        "referenced exact bytes are bounded"

    Expect.isError
        (AgentEvent.tryAdmit limits eventId threadId source EventKind.Input [ longPreview ])
        "bounded previews cannot hide an oversized model projection"

let ``event admission rejects invalid limits`` () =
    let invalid = { limits with maxParts = -1 }

    Expect.isError
        (AgentEvent.tryAdmit invalid eventId threadId source EventKind.Startup [])
        "misconfigured limits fail closed"

let tests =
    testList
        "Galatea.Core.DomainTests"
        [ testList
              "unit"
              [ testCase
                    "content digests use canonical lower-case SHA-256"
                    ``content digests use canonical lower-case SHA-256``
                testCase
                    "exact content references reject malformed metadata"
                    ``exact content references reject malformed metadata``
                testCase
                    "event admission preserves runtime identity thread source and kind"
                    ``event admission preserves runtime identity thread source and kind``
                testCase
                    "event admission bounds part count and inline UTF-8 bytes"
                    ``event admission bounds part count and inline UTF-8 bytes``
                testCase
                    "event admission bounds referenced bytes and previews"
                    ``event admission bounds referenced bytes and previews``
                testCase "event admission rejects invalid limits" ``event admission rejects invalid limits`` ] ]
