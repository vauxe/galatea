namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal StatusTool =
    let create contentLimits (store: Store) =
        let status =
            ToolContracts.declaration
                "status"
                "Show Session and Goal state, token budget and usage, capacity, pending children, and up to 32 unfinished calls."
                "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"

        [ { declaration = status
            isAvailable = fun _ -> true
            resources = (fun _ _ -> Ok(CallResources.execution None))

            execute =
              fun context call _ ->
                  task {
                      match MachineJson.parseObject "status arguments" (ExactText.value call.arguments) with
                      | Error reason ->
                          return
                              CallOutcome.Refused(
                                  Problem.create (Content.text contentLimits reason |> Failures.require)
                              )
                      | Ok arguments when arguments.EnumerateObject() |> Seq.isEmpty |> not ->
                          return
                              CallOutcome.Refused(
                                  Problem.create (
                                      Content.text contentLimits "status accepts no arguments." |> Failures.require
                                  )
                              )
                      | Ok _ ->
                          let resources = store.Resources context.session |> Failures.require
                          let goal = store.Goal context.session |> Failures.require

                          let calls = store.ActiveCalls(session = context.session) |> Failures.require

                          let value =
                              {| state = store.SessionState context.session |> Failures.require
                                 goal = goal |> Option.map GoalPresentation.snapshot
                                 balance = resources.balance
                                 tokens_charged = resources.tokens_charged
                                 capacity = resources.capacity
                                 pending_children = store.PendingChildren context.session |> Failures.require
                                 calls =
                                  calls
                                  |> List.truncate 32
                                  |> List.map (fun (call, state) ->
                                      {| call = CallId.toText call.id
                                         state = state |})
                                 more = calls.Length > 32 |}

                          return
                              CallOutcome.Returned(
                                  ToolOutput.Content(
                                      Some(
                                          store.TextContent(
                                              contentLimits,
                                              "application/json",
                                              JsonSerializer.Serialize value
                                          )
                                          |> Failures.require
                                      )
                                  )
                              )
                  } } ]
