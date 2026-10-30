namespace Galatea.Tui

open System
open System.Text.Json
open Galatea.Protocol

/// Pure shell-output presentation. Message admission belongs to the client coordinator.
module internal ClientShell =
    let append (text: string) (previous: ClientItem) =
        let content =
            if text.StartsWith(previous.text, StringComparison.Ordinal) then
                ClientText.append (text.Substring previous.text.Length) previous.textContent
            else
                ClientText.ofString text

        { previous with textContent = content }

    let capture (host: string) id share (result: ShellResult) =
        let text =
            [ if result.captured && result.output <> "" then
                  result.output
              if not result.captured then
                  "[Command output was not captured]"
              if result.screenOmitted then
                  "[Screen-control output omitted]"
              if result.partial then
                  "[Command output capture partial]"
              if result.truncated then
                  "[Output capture limit reached]" ]
            |> String.concat "\n"

        let outcome =
            result.problem
            |> Option.defaultValue (
                if result.interrupted then
                    "Interrupted"
                else
                    result.exitCode
                    |> Option.map (sprintf "Exit %d")
                    |> Option.defaultValue "Outcome unknown"
            )

        // The model's sourced execution record and the displayed output have
        // different purposes. Keep exact boundaries so reopening can project
        // the output without parsing or removing command-produced text.
        let prefix =
            "User shell: "
            + result.command
            + "\nDirectory: "
            + result.directory
            + "\n"
            + outcome
            + "\n"

        let metadata =
            JsonSerializer.SerializeToElement
                {| command = result.command
                   directory = result.directory
                   host = host
                   exit_code = result.exitCode
                   interrupted = result.interrupted
                   captured = result.captured
                   truncated = result.truncated
                   output_kind = "stdio"
                   screen_omitted = result.screenOmitted
                   partial = result.partial
                   problem = result.problem
                   output_offset = prefix.Length
                   output_length = result.output.Length |}

        let entry =
            { ClientConversations.item
                  ("shell:" + id)
                  ItemKind.Shell
                  "User shell"
                  result.output
                  ClientItemSource.Local
                  (if share then ItemState.NotShared else ItemState.LocalOnly) with
                metadata = Some metadata }

        entry, prefix + text
