namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

/// Questions are retained tool calls; answers use ordinary, deduplicated user admission.
module internal QuestionTool =
    let summarize (request: ToolRequest) (returned: string option) =
        let generic = CallSummary.generic request returned

        match UserQuestions.parse request.arguments with
        | Ok(question, _) ->
            { generic with
                action = "Ask"
                subject = Some question }
        | Error _ -> generic

    let create limits (store: Store) =
        { declaration = UserQuestions.declaration
          summarize = summarize
          prepare =
            fun id call ->
                UserQuestions.decode id call.arguments
                |> Result.mapError (ToolContracts.diagnosticText "ask_user" "invalid_arguments")
                |> Result.map (fun question ->
                    { resources = CallResources.execution (Some "user-questions")
                      run =
                        fun context cancellation ->
                            ToolContracts.guardExecution limits cancellation (fun () ->
                                task {
                                    cancellation.ThrowIfCancellationRequested()

                                    if
                                        (store.PendingQuestions context.session |> Result.defaultWith invalidOp)
                                            .Length
                                        >= UserQuestions.maximumPending
                                    then
                                        return
                                            CallOutcome.Refused(
                                                ToolContracts.refusal
                                                    limits
                                                    "ask_user"
                                                    "capacity"
                                                    "There are already 32 unanswered questions. Resolve existing questions before asking another."
                                            )
                                    else
                                        let identity = CallId.toText context.callId

                                        let result =
                                            JsonSerializer.Serialize
                                                {| status = "awaiting_answer"
                                                   question_id = identity
                                                   question = question.text
                                                   options = question.options
                                                   free_text = true |}

                                        return
                                            CallOutcome.Returned(
                                                Some(Content.text limits result |> Result.defaultWith invalidOp)
                                            )
                                }) }) }

    let answer limits (store: Store) session question (text: string) =
        if String.IsNullOrWhiteSpace text then
            Error "An explicit nonempty answer is required."
        else
            store.Session session
            |> Result.bind (function
                | None -> Error "Session is unavailable."
                | Some target ->
                    Content.text
                        limits
                        (JsonSerializer.Serialize
                            {| question_id = CallId.toText question
                               answer = text |})
                    |> Result.bind (fun content ->
                        store.AdmitMessage(
                            limits,
                            { requestId = "question-answer:" + CallId.toText question
                              selector = target.selector
                              requestedWorkdir = None
                              binding = target.binding
                              content = content },
                            target = session,
                            question = question
                        )))
