namespace Galatea.App.Tools

open Galatea.Core
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal MemoryTool =
    [<RequireQualifiedAccess>]
    type private Action =
        | Read
        | Write of string
        | Append of string
        | Clear

    let private parse arguments =
        result {
            let! root = ToolJson.parseObject [ "action"; "content" ] arguments
            let! action = ToolJson.requiredString root "action"

            match action with
            | "write" -> return! ToolJson.requiredString root "content" |> Result.map Action.Write
            | "append" -> return! ToolJson.requiredString root "content" |> Result.map Action.Append
            | "read"
            | "clear" ->
                do!
                    check
                        (StrictJson.tryProperty "content" root |> Option.isNone)
                        "This action does not take 'content'."

                return if action = "read" then Action.Read else Action.Clear
            | _ -> return! Error "'action' must be read, write, append, or clear."
        }

    let create dataDirectory : ToolAdapter =
        let locate workspace =
            Workspace.projectMemoryDirectory workspace
            |> ofOption "This Session has no workspace."
            |> Result.map (ProjectMemory.forBoundWorkspace dataDirectory)

        let execute (context: ToolContext) arguments =
            result {
                let! action = parse arguments
                let! file = locate context.settings.workspace
                do! ToolPaths.confirm context file.Path |> Result.map ignore

                match action with
                | Action.Read -> return! file.Read() |> Result.map (Option.defaultValue "Project memory is empty.")
                | Action.Write content ->
                    return! file.Write(content) |> Result.map (fun () -> "Project memory written.")
                | Action.Append content ->
                    return! file.Append(content) |> Result.map (fun () -> "Project memory appended.")
                | Action.Clear ->
                    return!
                        file.Clear()
                        |> Result.map (fun removed ->
                            if removed then
                                "Project memory cleared."
                            else
                                "Project memory is already empty.")
            }

        {
            spec =
                {
                    name = BuiltInTool.Memory
                    description =
                        $"Read, replace, append literal text to, or clear this project's persistent MEMORY.md. The saved file is limited to {ProjectMemory.maximumLines} lines and {ProjectMemory.maximumBytes} UTF-8 bytes."
                    schema =
                        """{"type":"object","additionalProperties":false,"properties":{"action":{"type":"string","enum":["read","write","append","clear"]},"content":{"type":"string","description":"Required for write and append. Omit for read and clear."}},"required":["action"]}"""
                }
            source = ToolSource.Local "Galatea"
            effect = ToolEffect.IsolatedWrite
            requiresWorkspace = true
            inlineWait = fun _ -> ToolInlineWait.milliseconds 30000u
            target =
                fun scope arguments ->
                    parse arguments
                    |> Result.bind (fun _ -> locate scope.workspace)
                    |> Result.map (fun file -> Target.Path file.Path)
            run =
                fun context arguments cancellation ->
                    cancellation.ThrowIfCancellationRequested()

                    let outcome =
                        if context.isChild then
                            Outcome.Denied "Only root Sessions can use the memory tool."
                        elif
                            context.settings.mode = PermissionMode.Plan
                            || not (Workspace.isWritable context.settings.workspace)
                        then
                            Outcome.Denied "The memory tool requires a writable workspace outside Plan mode."
                        else
                            match execute context arguments with
                            | Ok text -> Outcome.Returned [ Part.Text text ]
                            | Error reason -> Outcome.Failed reason

                    Task.FromResult(ToolResult.ofOutcome outcome)
        }
