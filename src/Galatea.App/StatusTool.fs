namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal StatusTool =
    let create contentLimits (store: Store) (catalog: unit -> ToolAdapter list) =
        let status =
            ToolContracts.declaration
                "status"
                "Show Session state, token usage, unfinished Calls, and the latest result of each check."
                "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"

        [ { declaration = status
            isAvailable = fun _ -> true
            bind = ToolAdapter.binding (status.contractKey) ReplayPolicy.Repeatable (fun _ _ -> Ok None)
            reconcile = None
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
                          let session = store.Session context.session |> Failures.require |> Option.get
                          let resources = store.Resources context.session |> Failures.require
                          let goal = store.Goal context.session |> Failures.require

                          let offered =
                              ToolAdapter.offered
                                  ToolContracts.publication
                                  (goal |> Option.exists Goals.isOpen)
                                  (store.ToolSelection context.session |> Failures.require)
                                  session
                                  (catalog ())

                          let checks = store.LatestChecks context.session |> Failures.require

                          let calls = store.ActiveCalls(session = context.session) |> Failures.require

                          let value =
                              {| state = store.SessionState context.session |> Failures.require
                                 goal = goal |> Option.map GoalPresentation.snapshot
                                 latest_checks =
                                  checks
                                  |> List.map (fun item ->
                                      {| call = CallId.toText item.call
                                         requirement = item.requirement
                                         verdict = CheckResults.verdict item.verdict |})
                                 binding = session.binding
                                 balance = resources.balance
                                 tokens_charged = resources.tokens_charged
                                 capacity = resources.capacity
                                 offered_tools = offered |> List.map _.name
                                 pending_completions = store.DeferredResults context.session |> Failures.require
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
