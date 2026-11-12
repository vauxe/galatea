namespace Galatea.Runtime

open System
open System.Text.Json
open Galatea.Core

/// Backend-defined authority. The identity covers the concrete adapter configuration and declaration.
type ToolAuthority =
    { declaration: ToolDeclaration
      identity: string
      boundary: string }

/// Only backend code creates this scope; tool arguments cannot supply it.
type ToolAuthorization =
    { authority: ToolAuthority
      taskScope: bool
      workspace: string }

[<RequireQualifiedAccess>]
type AuthorizationAction =
    | Host of HostExecutionAction
    | Tool of ToolAuthorization * ToolRequest

    member this.workspace =
        match this with
        | Host action -> action.workspace
        | Tool(scope, _) -> scope.workspace

    member this.launch =
        match this with
        | Host action -> action.launch
        | Tool _ -> None

module AuthorizationAction =
    let evidence =
        function
        | AuthorizationAction.Host action ->
            JsonSerializer.SerializeToElement(
                {| request =
                    {| command = action.request.command
                       workingDirectory = action.request.workingDirectory
                       reason = action.request.reason
                       permissions = HostAccess.granted |}
                   workspace = action.workspace
                   launch = action.launch
                   input = action.input |},
                Serialization.options
            )
        | AuthorizationAction.Tool(scope, request) ->
            use arguments = JsonDocument.Parse(ExactText.value request.arguments)

            use schema =
                JsonDocument.Parse(ExactText.value scope.authority.declaration.inputSchema)

            JsonSerializer.SerializeToElement
                {| tool = request.name
                   tool_description = scope.authority.declaration.description
                   input_schema = schema.RootElement
                   arguments = arguments.RootElement
                   boundary = scope.authority.boundary
                   workspace = scope.workspace
                   authorization_lifetime =
                    if scope.taskScope then
                        "All calls to this tool within this boundary for the root task, including its children, until Stop, Close, or backend restart."
                    else
                        "This exact invocation only." |}

    let question id =
        function
        | AuthorizationAction.Host action -> HostExecutionAction.question id action
        | AuthorizationAction.Tool(scope, request) as action ->
            let answer =
                if scope.taskScope then
                    "Approve for task"
                else
                    "Approve once"

            let text = sprintf "Authorize %s?\n%s" request.name ((evidence action).GetRawText())

            if Utf8.byteCount text > HostExecutionAction.maximumQuestionBytes then
                invalidOp "The complete authorization question exceeds its presentation limit."

            { id = id
              text = text
              options = [ "Deny"; answer ] }

    let answer action =
        match action with
        | AuthorizationAction.Tool(scope, _) when scope.taskScope -> "Approve for task"
        | _ -> HostExecutionRequest.approvalAnswer
