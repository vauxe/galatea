namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal BuiltinTools =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let fingerprint values =
        Canonical.fields values
        |> Utf8.encode
        |> ContentDigest.compute Int64.MaxValue
        |> require
        |> ContentDigest.toText

    let declaration name description schema =
        let hash =
            Canonical.fields [ name; description; schema ]
            |> Utf8.encode
            |> ContentDigest.compute Int64.MaxValue
            |> require
            |> ContentDigest.toText

        { name = name
          description = description
          inputSchema = ExactText.tryCreate 65_536L schema |> require
          contractKey = hash }

    let create contentLimits (store: Store) =
        let status =
            declaration
                "status"
                "Show current Session state, token usage, and up to 32 unfinished Calls."
                "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"

        [ { declaration = status
            requiresWrite = false
            bind = ToolAdapter.binding (status.contractKey) ReplayPolicy.Repeatable (fun _ _ -> Ok None)
            reconcile = None
            execute =
              fun context call _ ->
                  task {
                      match MachineJson.parseObject "status arguments" (ExactText.value call.arguments) with
                      | Error reason ->
                          return CallOutcome.Refused(Problem.create (Content.text contentLimits reason |> require))
                      | Ok arguments when arguments.EnumerateObject() |> Seq.isEmpty |> not ->
                          return
                              CallOutcome.Refused(
                                  Problem.create (Content.text contentLimits "status accepts no arguments." |> require)
                              )
                      | Ok _ ->
                          let calls =
                              store.ActiveCalls()
                              |> require
                              |> List.filter (fun (call, _) -> call.session = context.session)

                          let value =
                              {| state = store.SessionState context.session |> require
                                 goal = store.Goal context.session |> require |> Option.map GoalPresentation.snapshot
                                 tokens_charged = store.BudgetUsage context.session |> require
                                 pending_completions = store.DeferredResults context.session |> require
                                 calls =
                                  calls
                                  |> List.truncate 32
                                  |> List.map (fun (call, state) ->
                                      {| call = CallId.toText call.id
                                         state = state |})
                                 more = calls.Length > 32 |}

                          return
                              CallOutcome.Returned(
                                  Some(Content.text contentLimits (JsonSerializer.Serialize value) |> require)
                              )
                  } } ]
