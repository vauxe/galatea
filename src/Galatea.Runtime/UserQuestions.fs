namespace Galatea.Runtime

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Core

/// Runtime owns question admission and the retained arguments used by answer and recovery operations.
module UserQuestions =
    let toolName = "ask_user"
    let maximumPending = 32

    let declaration =
        ToolDeclaration.create
            toolName
            "Ask one decision or clarification the user must supply. Optional choices never exclude free text. The result records a question, not an answer or approval. The client presents choices and a free-text answer field. If no independent work remains, end the turn; with an active Goal use goal_decide waiting. Only an explicit user answer resolves the question."
            (ExactText.tryCreate
                65_536L
                """{"type":"object","properties":{"question":{"type":"string","minLength":1,"description":"At most 4096 UTF-8 bytes."},"options":{"type":"array","maxItems":6,"uniqueItems":true,"items":{"type":"string","minLength":1,"description":"At most 256 UTF-8 bytes."}}},"required":["question"],"additionalProperties":false}"""
             |> Result.defaultWith (fun error -> invalidOp error.Message))

    let decode id (arguments: ExactText) =
        try
            use document = JsonDocument.Parse(ExactText.value arguments)
            let root = document.RootElement
            let names = HashSet<string>(StringComparer.Ordinal)

            for field in root.EnumerateObject() do
                if not (names.Add field.Name) then
                    invalidOp ("Duplicate question field: " + field.Name)

                if field.Name <> "question" && field.Name <> "options" then
                    invalidOp ("Unknown question field: " + field.Name)

            let text maximum (value: JsonElement) =
                let text = value.GetString() |> Option.ofObj |> Option.defaultValue ""

                if String.IsNullOrWhiteSpace text || Utf8.byteCount text > maximum then
                    invalidOp (sprintf "Question text must be nonempty and at most %d UTF-8 bytes." maximum)

                text

            let question = root.GetProperty "question" |> text 4096

            let options =
                match root.TryGetProperty "options" with
                | true, value -> value.EnumerateArray() |> Seq.map (text 256) |> Seq.toList
                | _ -> []

            if options.Length > 6 || (List.distinct options).Length <> options.Length then
                invalidOp "options must contain at most six distinct choices."

            Ok
                { id = id
                  text = question
                  options = options }
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? KeyNotFoundException
        | :? ArgumentException as error -> Error error.Message

    /// Only recognized, validated tool requests can become user questions.
    let decodeTool id (tool: ToolRequest) =
        if tool.name = toolName then
            decode id tool.arguments
        else
            Error "This tool does not request user input."
