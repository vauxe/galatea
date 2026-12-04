namespace Galatea.Tui

open System

/// Pure shell-output presentation. Message admission belongs to the client coordinator.
module internal ClientShell =
    let append (text: string) (previous: ClientItem) =
        let content =
            if text.StartsWith(previous.text, StringComparison.Ordinal) then
                ClientText.append (text.Substring previous.text.Length) previous.textContent
            else
                ClientText.ofString text

        { previous with textContent = content }

    let capture id share (result: ShellResult) =
        let text =
            [
                if result.captured && result.output <> "" then
                    result.output
                if not result.captured then
                    "[Command output was not captured]"
                if result.screenOmitted then
                    "[Screen-control output omitted]"
                if result.partial then
                    "[Command output capture partial]"
                if result.truncated then
                    "[Output capture limit reached]"
            ]
            |> String.concat "\n"

        let outcome =
            result.problem
            |> Option.orElseWith (fun () ->
                if result.interrupted then
                    Some "Interrupted"
                else
                    result.exitCode |> Option.map ((fun value1 -> $"Exit {value1}")))

        // The model's sourced execution record and the displayed output have
        // different purposes. Keep exact boundaries so reopening can project
        // the output without parsing or removing command-produced text.
        let prefix =
            "User shell: "
            + result.command
            + "\nDirectory: "
            + result.directory
            + "\n"
            + defaultArg outcome "Outcome unknown"
            + "\n"

        let warnings =
            [
                if not result.captured then
                    "Output was not captured"
                if result.screenOmitted then
                    "Screen-control output omitted"
                if result.partial then
                    "Output capture partial"
                if result.truncated then
                    "Output capture limit reached"
            ]

        let shell =
            ShellMetadata.Completed
                {
                    command = result.command
                    outcome = outcome
                    warnings = warnings
                    outputRange = prefix.Length, result.output.Length
                }

        let entry =
            ((ClientConversations.item
                ("shell:" + id)
                ItemKind.Shell
                "User shell"
                result.output
                ClientItemSource.Local
                (if share then ItemState.NotShared else ItemState.LocalOnly))
             |> ClientItem.metadata (
                 Some
                     { ItemMetadata.empty with
                         shell = Some shell
                     }
             ))

        entry, prefix + text
