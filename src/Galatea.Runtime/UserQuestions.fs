namespace Galatea.Runtime

open System
open Galatea.Core
open Galatea.Json

/// Runtime owns question admission and the retained arguments used by answer and recovery operations.
module UserQuestions =
    let toolName = "ask_user"
    let maximumPending = 32

    /// Shape of the `ask_user` arguments. Field names are the JSON member names.
    type QuestionArguments =
        { question: string
          options: string list option }


    let declaration =
        ToolDeclaration.create
            toolName
            "Ask one decision or clarification the user must supply. Optional choices never exclude free text. The result records a question, not an answer or approval. The client presents choices and a free-text answer field. If no independent work remains, end the turn; with an active Goal use goal_decide waiting. Only an explicit user answer resolves the question."
            (ExactText.tryCreate
                65_536L
                """{"type":"object","properties":{"question":{"type":"string","minLength":1,"description":"At most 4096 UTF-8 bytes."},"options":{"type":"array","maxItems":6,"uniqueItems":true,"items":{"type":"string","minLength":1,"description":"At most 256 UTF-8 bytes."}}},"required":["question"],"additionalProperties":false}"""
             |> Result.defaultWith (fun error -> invalidOp error.Message))

    let private validateText path maximum (text: string) =
        if String.IsNullOrWhiteSpace text || Utf8.byteCount text > maximum then
            Error(sprintf "%s must be nonempty and at most %d UTF-8 bytes." path maximum)
        else
            Ok text

    let private validateOptions (options: string list) =
        options
        |> List.mapi (fun index option -> validateText (sprintf "$.options[%d]" index) 256 option)
        |> List.fold
            (fun state next ->
                match state, next with
                | Ok items, Ok item -> Ok(item :: items)
                | Error error, _
                | _, Error error -> Error error)
            (Ok [])
        |> Result.map List.rev
        |> Result.bind (fun items ->
            if items.Length > 6 || (List.distinct items).Length <> items.Length then
                Error "$.options must contain at most six distinct choices."
            else
                Ok items)

    /// The validated question text and choices.
    let parse (arguments: ExactText) =
        StrictJson.decode<QuestionArguments> (ExactText.value arguments)
        |> Result.bind (fun dto ->
            validateText "$.question" 4096 dto.question
            |> Result.bind (fun question ->
                validateOptions (Option.defaultValue [] dto.options)
                |> Result.map (fun options -> question, options)))

    let decode id (arguments: ExactText) =
        parse arguments
        |> Result.map (fun (question, options) ->
            { id = id
              text = question
              options = options })

    /// Only recognized, validated tool requests can become user questions.
    let decodeTool id (tool: ToolRequest) =
        if tool.name = toolName then
            decode id tool.arguments
        else
            Error "This tool does not request user input."
