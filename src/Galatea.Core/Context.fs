namespace Galatea.Core

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Context =
    let internal window newest =
        match
            newest
            |> List.tryPick (fun e ->
                match e.event with
                | Event.Compaction(n, text, _) -> Some(n, text)
                | (Event.Input _ | Event.ModelTurn _ | Event.ToolResult _ | Event.Rewind _) -> None)
        with
        | None -> None, newest
        | Some(cutoff, text) -> Some text, List.takeWhile (fun e -> e.seq > cutoff) newest

    // The active window is newest first, as supplied to Ports.estimate.
    let render systemPrefix summary newest =
        let prepend messages e =
            match e.event with
            | (Event.Compaction _ | Event.Rewind _) -> messages
            | Event.Input(source, text, media) -> Message.Prompt(source, text, media) :: messages
            | Event.ToolResult r ->
                match messages with
                | Message.ToolResults results :: rest -> Message.ToolResults(r :: results) :: rest
                | (Message.Prompt _ | Message.Model _) :: _
                | [] -> Message.ToolResults [ r ] :: messages
            | Event.ModelTurn(turn, _) ->
                let blocks =
                    match turn with
                    | TurnContent.ToolCalls blocks -> blocks
                    | (TurnContent.FinalText blocks | TurnContent.Truncated blocks) -> List.map TurnBlock.Content blocks
                    | TurnContent.Refused reason -> [ TurnBlock.Content(ContentBlock.Text reason) ]

                Message.Model blocks :: messages

        {
            systemPrefix = systemPrefix
            summary = summary
            messages = List.fold prepend [] newest
        }

    let project systemPrefix entries =
        History.newestFirst entries |> window ||> render systemPrefix
