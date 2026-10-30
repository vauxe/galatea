namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

/// Questions are retained tool calls; answers use ordinary, deduplicated user admission.
module internal QuestionTool =
    let private parse input =
        MachineJson.parseObject "ask_user arguments" (ExactText.value input)
        |> Result.bind (fun root ->
            try
                for field in root.EnumerateObject() do
                    if field.Name <> "question" && field.Name <> "options" then
                        invalidOp ("Unknown question field: " + field.Name)

                let question = JsonValue.stringField root "question"

                if String.IsNullOrWhiteSpace question || Utf8.byteCount question > 4096 then
                    invalidOp "question must be nonempty and at most 4096 UTF-8 bytes."

                let options =
                    JsonValue.field root "options"
                    |> Option.map (fun value -> JsonValue.items value |> List.map JsonValue.asString)
                    |> Option.defaultValue []

                if options.Length > 6 || (List.distinct options).Length <> options.Length then
                    invalidOp "options must contain at most six distinct choices."

                if
                    options
                    |> List.exists (fun value -> String.IsNullOrWhiteSpace value || Utf8.byteCount value > 256)
                then
                    invalidOp "Each option must be nonempty and at most 256 UTF-8 bytes."

                Ok(question, options)
            with
            | JsonValue.InvalidJson reason -> Error reason
            | :? InvalidOperationException as error -> Error error.Message
            | :? ArgumentException as error -> Error error.Message)

    let create limits (store: Store) =
        { declaration =
            ToolContracts.declaration
                "ask_user"
                "Ask one decision or clarification the user must supply. Optional choices never exclude free text. The result records a question, not an answer or approval. The client presents choices and a free-text answer field. If no independent work remains, end the turn; with an active Goal use goal_decide waiting. Only an explicit user answer resolves the question."
                """{"type":"object","properties":{"question":{"type":"string","minLength":1,"description":"At most 4096 UTF-8 bytes."},"options":{"type":"array","maxItems":6,"uniqueItems":true,"items":{"type":"string","minLength":1,"description":"At most 256 UTF-8 bytes."}}},"required":["question"],"additionalProperties":false}"""
          isAvailable = fun _ -> true
          resources =
            fun _ call ->
                parse call.arguments
                |> Result.map (fun _ -> CallResources.execution (Some "user-questions"))
                |> Result.mapError (ToolContracts.diagnosticText "ask_user" "invalid_arguments")
          execute =
            fun context call cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    match parse call.arguments with
                    | Error reason ->
                        return CallOutcome.Refused(ToolContracts.refusal limits "ask_user" "invalid_arguments" reason)
                    | Ok(question, options) ->
                        if
                            (store.PendingQuestions context.session |> Result.defaultWith invalidOp).Length
                            >= 32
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
                                       question = question
                                       options = options
                                       free_text = true |}

                            return
                                CallOutcome.Returned(
                                    ToolOutput.Content(Some(Content.text limits result |> Result.defaultWith invalidOp))
                                )
                } }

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
