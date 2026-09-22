namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module internal ClientPresentation =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let session (store: Store) window (session: Session) =
        let controls = store.Controls session.id |> require
        let charged = store.BudgetUsage session.id |> require

        let calls =
            store.ActiveCalls()
            |> require
            |> List.filter (fun (call, _) -> call.session = session.id)

        { session = SessionId.toText session.id
          selector = session.selector
          parent =
            session.assignment
            |> Option.map (fun assignment -> SessionId.toText assignment.parent)
          state = store.SessionState session.id |> require
          goal = store.Goal session.id |> require |> Option.map GoalPresentation.snapshot
          binding =
            { model = session.binding.model
              reasoning_effort = session.binding.reasoningEffort
              workdir = session.binding.workingDirectory
              tools = Set.toList session.binding.tools
              read_scope = session.binding.readScope
              write_scope = session.binding.writeScope }
          balance = controls.budget |> Option.map (fun budget -> max 0L (budget - charged))
          tokens_charged = charged
          blocked_calls =
            calls
            |> List.choose (fun (call, state) ->
                if state = "blocked" then
                    Some(CallId.toText call.id)
                else
                    None)
          running_calls = calls |> List.filter (fun (_, state) -> state = "running") |> List.length
          context =
            { estimated_tokens = None
              window_tokens = window } }

    let call limits (call: Call) (attempt: Attempt option) state =
        let preview body =
            Content.preview body |> ContentPreview.text limits.maxPreviewUtf8Bytes

        let target =
            match call.target with
            | CallTarget.Model ->
                match attempt |> Option.bind _.request |> Option.map _.purpose with
                | Some(ModelPurpose.Compact _) -> "compact"
                | Some(ModelPurpose.Assess _) -> "assessment"
                | _ -> "model"
            | CallTarget.Reply _ -> "reply"
            | CallTarget.Tool(tool, _) -> tool.name

        let result, problem, retry =
            match attempt |> Option.bind _.outcome with
            | Some(CallOutcome.Returned(AttemptOutput.Content body)) -> body |> Option.map preview, None, None
            | Some(CallOutcome.Refused detail)
            | Some(CallOutcome.Failed detail)
            | Some(CallOutcome.Indeterminate detail) -> None, Some(preview (Problem.detail detail)), None
            | Some(CallOutcome.RetryAt(Instant due, detail)) ->
                None,
                Some(preview (Problem.detail detail)),
                Some(DateTimeOffset.FromUnixTimeMilliseconds(due).ToString("O"))
            | _ -> None, None, None

        { session = SessionId.toText call.session
          call = CallId.toText call.id
          target = target
          state =
            match state with
            | CallState.Admitted -> "admitted"
            | CallState.Running -> "running"
            | CallState.Settled -> "settled"
            | CallState.Blocked -> "blocked"
          sequence = attempt |> Option.map _.position |> Option.defaultValue call.position
          attempt = attempt |> Option.map (fun value -> AttemptId.toText value.id)
          arguments =
            match call.target with
            | CallTarget.Tool(tool, _) ->
                Some(ExactText.value tool.arguments |> ContentPreview.text limits.maxPreviewUtf8Bytes)
            | _ -> None
          result = result
          problem = problem
          retry_at = retry }
