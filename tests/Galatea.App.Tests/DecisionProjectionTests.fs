module Galatea.App.DecisionProjectionTests

open Expecto
open Galatea.App
open Galatea.App.ProviderProtocol
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private limits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private tool name arguments =
    ModelToolCall
        { tool = ToolName name
          args = ToolArgs arguments }

let private response parts = ModelResponse.ofParts parts None

let private publication =
    ToolPublication.tryCreate 1024L 4096L "lookup" "Look up one value." "{\"type\":\"object\"}"
    |> requireOk "publication"

let ``provider parts decode to one ordered decision`` () =
    let projected =
        response
            [ tool
                  DecisionProjection.scheduleReminderToolName
                  """{"key":"wake-up","due":{"kind":"relative","after_ms":1000},"content":[{"type":"text","text":"wake"}]}"""
              tool "lookup" "{\"query\":\"value\"}"
              ModelContent(ProviderProtocol.ContentPart.Text "done") ]
        |> DecisionProjection.decodeTarget limits { maxActions = 3 } Set.empty true true [ publication ]
        |> requireOk "decision"
        |> Decision.calls

    match projected with
    | [ CapabilityCall.ScheduleReminder(key, ReminderDue.Relative 1000L, reminder)
        CapabilityCall.Tool request
        CapabilityCall.Reply reply ] ->
        Expect.equal (ReminderKey.value key) "wake-up" "the reminder keeps its caller-selected key"

        Expect.equal
            (reminder
             |> AgentContent.content
             |> List.map (function
                 | ContentPart.Text value -> ExactText.value value
                 | _ -> ""))
            [ "wake" ]
            "reminder content is exact"

        Expect.equal
            (ToolRequest.contract request)
            (ToolPublication.contract publication)
            "the exact tool contract is retained"

        Expect.equal (reply |> AgentContent.content |> List.length) 1 "assistant content becomes one reply call"
    | value -> failtestf "unexpected decision: %A" value

let ``reminder functions follow the offered capability`` () =
    let reminder =
        response
            [ tool
                  DecisionProjection.scheduleReminderToolName
                  """{"key":"wake-up","due":{"kind":"absolute","at":1000},"content":[{"type":"text","text":"wake"}]}""" ]

    Expect.isError
        (DecisionProjection.decodeTarget limits { maxActions = 1 } Set.empty false true [] reminder)
        "an unavailable reminder function is rejected"

    let cancel =
        response [ tool DecisionProjection.cancelReminderToolName "{\"key\":\"wake-up\"}" ]
        |> DecisionProjection.decodeTarget limits { maxActions = 1 } Set.empty true true []
        |> requireOk "cancel decision"
        |> Decision.calls

    let key = ReminderKey.tryCreate "wake-up" |> requireOk "reminder key"
    Expect.equal cancel [ CapabilityCall.CancelReminder key ] "cancellation retains the target identity"

let tests =
    testList
        "Galatea.App.DecisionProjectionTests"
        [ testList
              "unit"
              [ testCase
                    "provider parts decode to one ordered decision"
                    ``provider parts decode to one ordered decision``
                testCase
                    "reminder functions follow the offered capability"
                    ``reminder functions follow the offered capability`` ] ]
