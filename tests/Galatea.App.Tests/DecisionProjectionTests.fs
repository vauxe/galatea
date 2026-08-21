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
                  """{"schedule":{"kind":"relative","after_ms":1000},"content":[{"type":"text","text":"wake"}]}"""
              tool "lookup" "{\"query\":\"value\"}"
              ModelContent(ContentPart.Text "done") ]
        |> DecisionProjection.decodeTarget limits { maxEffects = 3 } true true true [ publication ]
        |> requireOk "decision"
        |> Decision.effects

    match projected with
    | [ Effect.ScheduleReminder(ReminderScheduleRequest.Relative 1000L, reminder)
        Effect.CallTool request
        Effect.Reply reply ] ->
        Expect.equal
            (reminder
             |> StateContent.content
             |> List.map (function
                 | AgentContent.Text value -> ExactText.value value
                 | _ -> ""))
            [ "wake" ]
            "reminder content is exact"

        Expect.equal
            (ToolRequest.contract request)
            (ToolPublication.contract publication)
            "the exact tool contract is retained"

        Expect.equal (reply |> StateContent.content |> List.length) 1 "assistant content becomes one reply effect"
    | value -> failtestf "unexpected decision: %A" value

let ``reminder functions follow the offered capability`` () =
    let reminder =
        response
            [ tool
                  DecisionProjection.scheduleReminderToolName
                  """{"schedule":{"kind":"absolute","at":1000},"content":[{"type":"text","text":"wake"}]}""" ]

    Expect.isError
        (DecisionProjection.decodeTarget limits { maxEffects = 1 } true false true [] reminder)
        "an unavailable reminder function is rejected"

    let reminderId =
        ReminderId.derive [ "projection-reminder" ] |> requireOk "reminder id"

    let cancel =
        response
            [ tool
                  DecisionProjection.cancelReminderToolName
                  ("{\"reminder_id\":\"" + ReminderId.toText reminderId + "\"}") ]
        |> DecisionProjection.decodeTarget limits { maxEffects = 1 } true true true []
        |> requireOk "cancel decision"
        |> Decision.effects

    Expect.equal cancel [ Effect.CancelReminder reminderId ] "cancellation retains the target identity"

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
