module Galatea.Core.PropertyTests

open System.Globalization
open Expecto
open FsCheck
open Galatea.Core
open Galatea.TestSupport

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid identity: %A" error

let tests =
    testList
        "Galatea.Core.PropertyTests"
        [ testList
              "unit"
              [ testPropertyWithConfig
                    fsConfig
                    "stable identity derivation is deterministic"
                    (fun (first: int64) (second: int64) ->
                        let material =
                            [ first.ToString(CultureInfo.InvariantCulture)
                              second.ToString(CultureInfo.InvariantCulture) ]

                        AgentId.derive material = AgentId.derive material)

                testCase "identity derivation preserves field boundaries" (fun () ->
                    let left = AgentId.derive [ "ab"; "c" ] |> requireOk
                    let right = AgentId.derive [ "a"; "bc" ] |> requireOk

                    Expect.notEqual
                        (AgentId.toText left)
                        (AgentId.toText right)
                        "different canonical fields cannot collapse to one identity")

                testCase "identity kinds are domain separated" (fun () ->
                    let material = [ "same-runtime-seed" ]
                    let agent = AgentId.derive material |> requireOk |> AgentId.toText
                    let thread = ThreadId.derive material |> requireOk |> ThreadId.toText
                    let event = EventId.derive material |> requireOk |> EventId.toText

                    let history =
                        EventId.derive material |> requireOk |> HistoryId.ofEvent |> HistoryId.toText

                    let goal = GoalId.derive material |> requireOk |> GoalId.toText
                    let memory = MemoryItemId.derive material |> requireOk |> MemoryItemId.toText
                    let operation = OperationId.derive material |> requireOk |> OperationId.toText

                    Expect.equal
                        (Set.ofList [ agent; thread; event; history; goal; memory; operation ]).Count
                        7
                        "each identity kind has its own domain"

                    Expect.isError (ThreadId.tryParse agent) "an agent identity cannot be parsed as a thread identity")

                testPropertyWithConfig fsConfig "rendered identities parse exactly" (fun (seed: int64) ->
                    let material = [ seed.ToString(CultureInfo.InvariantCulture) ]
                    let expected = EventId.derive material |> requireOk
                    let rendered = EventId.toText expected

                    EventId.tryParse rendered = Ok expected)

                testCase "identity derivation requires runtime material" (fun () ->
                    Expect.isError (AgentId.derive []) "an identity cannot be derived from an absent runtime seed")

                testCase "identity derivation bounds runtime material" (fun () ->
                    let tooManyParts = List.replicate (Identity.maximumMaterialParts + 1) "x"
                    let tooManyBytes = String.replicate (Identity.maximumMaterialUtf8Bytes + 1) "x"

                    Expect.isError (AgentId.derive tooManyParts) "identity work has a fixed field-count bound"
                    Expect.isError (AgentId.derive [ tooManyBytes ]) "identity work has a fixed UTF-8 byte bound")

                testCase "identity parsing rejects non-canonical text" (fun () ->
                    let canonical = EventId.derive [ "seed" ] |> requireOk |> EventId.toText

                    Expect.isError (EventId.tryParse (canonical.ToUpperInvariant())) "uppercase hex is not canonical"
                    Expect.isError (EventId.tryParse "event_00") "a truncated digest is invalid"
                    Expect.isError (EventId.tryParse null) "null is invalid boundary input")

                testCase "history identities retain their causal record kind" (fun () ->
                    let event = EventId.derive [ "history-event" ] |> requireOk
                    let operation = OperationId.derive [ "history-operation" ] |> requireOk
                    let attempt = AttemptId.derive operation 1L |> requireOk

                    for expected in
                        [ HistoryId.ofEvent event
                          HistoryId.ofOperation operation
                          HistoryId.ofAttempt attempt ] do
                        Expect.equal
                            (expected |> HistoryId.toText |> HistoryId.tryParse)
                            (Ok expected)
                            "a rendered history identity resolves its owning record")

                testPropertyWithConfig
                    fsConfig
                    "event source preserves runtime attribution"
                    (fun (adapterSeed: int64) (channelSeed: int64) ->
                        let adapter = "adapter-" + adapterSeed.ToString(CultureInfo.InvariantCulture)
                        let channel = "channel-" + channelSeed.ToString(CultureInfo.InvariantCulture)
                        let source = EventSource.tryCreate adapter channel None |> requireOk

                        EventSource.adapter source = adapter
                        && EventSource.channel source = channel
                        && EventSource.authenticatedPrincipal source = None)

                testCase "authenticated source binds principal to established assurance" (fun () ->
                    let principal =
                        AuthenticatedPrincipal.tryCreate "principal-42" "mTLS certificate" |> requireOk

                    let source =
                        EventSource.tryCreate "connector" "local-input" (Some principal) |> requireOk

                    let actual = EventSource.authenticatedPrincipal source |> Option.get

                    Expect.equal
                        (AuthenticatedPrincipal.identity actual)
                        "principal-42"
                        "the authenticated identity is explicit"

                    Expect.equal
                        (AuthenticatedPrincipal.assurance actual)
                        "mTLS certificate"
                        "the adapter records only the assurance it established")

                testCase "source identifiers are non-empty strict UTF-8 with a byte bound" (fun () ->
                    let atBoundary = String.replicate 85 "界"
                    let overBoundary = String.replicate 86 "界"
                    let invalidUtf16 = System.String(char 0xD800, 1)

                    Expect.isOk (EventSource.tryCreate atBoundary "channel" None) "255 UTF-8 bytes fit"
                    Expect.isError (EventSource.tryCreate overBoundary "channel" None) "258 UTF-8 bytes do not fit"
                    Expect.isError (EventSource.tryCreate "" "channel" None) "an empty adapter is invalid"
                    Expect.isError (EventSource.tryCreate "adapter" "" None) "an empty channel is invalid"

                    Expect.isError
                        (AuthenticatedPrincipal.tryCreate "principal" "")
                        "authentication cannot omit its assurance"

                    Expect.isError
                        (EventSource.tryCreate invalidUtf16 "channel" None)
                        "ill-formed UTF-16 cannot enter strict UTF-8 state") ] ]
