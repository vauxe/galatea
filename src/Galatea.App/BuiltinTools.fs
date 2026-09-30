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
        Canonical.encodeFields values
        |> Utf8.encode
        |> ContentDigest.compute
        |> ContentDigest.toText

    let declaration name description schema =
        let hash =
            Canonical.encodeFields [ name; description; schema ]
            |> Utf8.encode
            |> ContentDigest.compute
            |> ContentDigest.toText

        { name = name
          description = description
          inputSchema = ExactText.tryCreate 65_536L schema |> require
          contractKey = hash }

    let create contentLimits (store: Store) (catalog: unit -> ToolAdapter list) =
        let status =
            declaration
                "status"
                "Show Session state, token usage, unfinished Calls, and recorded check evidence and recent result Call IDs for goal_decide."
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
                          return CallOutcome.Refused(Problem.create (Content.text contentLimits reason |> require))
                      | Ok arguments when arguments.EnumerateObject() |> Seq.isEmpty |> not ->
                          return
                              CallOutcome.Refused(
                                  Problem.create (Content.text contentLimits "status accepts no arguments." |> require)
                              )
                      | Ok _ ->
                          let session = store.Session context.session |> require |> Option.get
                          let resources = store.Resources context.session |> require
                          let goal = store.Goal context.session |> require

                          let offered =
                              ToolAdapter.offered
                                  (store.ToolSelection context.session |> require)
                                  session.binding
                                  (catalog ())
                              |> fun declarations ->
                                  if goal |> Option.exists Goals.isOpen then
                                      GoalPolicy.declaration :: declarations
                                  else
                                      declarations

                          let evidence, results =
                              if goal |> Option.exists Goals.isOpen then
                                  let bind id request =
                                      catalog ()
                                      |> List.tryFind (fun tool -> tool.declaration.name = request.name)
                                      |> Option.map (ToolAdapter.bind id request)
                                      |> Option.defaultValue (Error "Tool adapter is unavailable.")

                                  store.GoalDecisionContext(context.session, bind) |> require
                              else
                                  [], []

                          let calls =
                              store.ActiveCalls()
                              |> require
                              |> List.filter (fun (call, _) -> call.session = context.session)

                          let value =
                              {| state = store.SessionState context.session |> require
                                 goal = goal |> Option.map GoalPresentation.snapshot
                                 check_evidence =
                                  evidence
                                  |> List.map (fun item ->
                                      {| call = CallId.toText item.call
                                         requirement = item.requirement
                                         version = item.version |> Option.map ContentDigest.toText
                                         verdict = CheckResults.verdict item.verdict |})
                                 recent_results = results |> List.map (fun (id, _) -> CallId.toText id)
                                 binding = session.binding
                                 balance = resources.balance
                                 tokens_charged = resources.tokens_charged
                                 capacity = resources.capacity
                                 offered_tools = offered |> List.map _.name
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
                                  Some(
                                      store.TransactWithContent(fun transaction ->
                                          store.TextContentIn(
                                              transaction,
                                              contentLimits,
                                              "application/json",
                                              JsonSerializer.Serialize value
                                          ))
                                      |> require
                                  )
                              )
                  } } ]
