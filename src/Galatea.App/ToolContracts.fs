namespace Galatea.App

open Galatea.Core
open Galatea.Runtime
open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

/// Shared declaration construction for built-in tools.
module internal ToolContracts =
    let schemaByteLimit = 65_536L

    type Operation =
        { name: string
          required: string list
          optional: string list }

    let declaration name description schema =
        ToolDeclaration.create
            name
            description
            (ExactText.tryCreate schemaByteLimit schema
             |> Result.mapError _.Message
             |> Result.defaultWith invalidOp)

    // The field sets describe the model contract; each tool's argument records must list the same fields.
    let operationDeclaration name description (schema: string) (operations: Operation list) =
        let root = (JsonNode.Parse(schema) |> nonNull).AsObject()
        let properties = (root["properties"] |> nonNull).AsObject()
        let variants = JsonArray()

        for operation in operations do
            let fields = JsonObject()
            fields["operation"] <- JsonSerializer.SerializeToNode {| ``const`` = operation.name |}

            for field in operation.required @ operation.optional do
                // Types and bounds live once in the root; each branch only selects permitted fields.
                properties[field] |> nonNull |> ignore
                fields[field] <- JsonObject()

            let variant = JsonObject()
            variant["properties"] <- fields
            variant["required"] <- JsonSerializer.SerializeToNode("operation" :: operation.required)
            variant["additionalProperties"] <- JsonValue.Create false
            variants.Add variant

        properties["operation"] <-
            JsonSerializer.SerializeToNode(
                {| ``type`` = "string"
                   ``enum`` = operations |> List.map _.name |}
            )

        root["oneOf"] <- variants
        declaration name description (root.ToJsonString())

    /// The members of a returned JSON object, or `None` for other text.
    let returnedObject (returned: string option) =
        returned
        |> Option.bind (fun text ->
            try
                use document = JsonDocument.Parse text

                if document.RootElement.ValueKind = JsonValueKind.Object then
                    Some(document.RootElement.Clone())
                else
                    None
            with :? JsonException ->
                None)

    let stringMember (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, item when item.ValueKind = JsonValueKind.String -> Option.ofObj (item.GetString())
        | _ -> None

    let integerMember (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, item when item.ValueKind = JsonValueKind.Number ->
            match item.TryGetInt64() with
            | true, number -> Some number
            | _ -> None
        | _ -> None

    let diagnosticText tool code reason =
        JsonSerializer.Serialize
            {| status = "refused"
               tool = tool
               code = code
               reason = UnicodeText.prefixUtf8Bytes 512L reason
               next_action =
                if code = "invalid_arguments" then
                    "Correct the indicated arguments before calling this tool again."
                else
                    "Review the reason and current state before choosing another action." |}

    let refusal limits tool code reason =
        diagnosticText tool code reason
        |> Content.text limits
        |> Result.defaultWith (fun _ -> Content.text limits "{\"status\":\"refused\"}" |> Result.defaultWith invalidOp)
        |> Problem.create

    /// Content of a `Failed` outcome that reports an unexpected exception message.
    let failure limits (reason: string) =
        UnicodeText.prefixUtf8Bytes 1024L reason
        |> Content.text limits
        |> Result.defaultWith invalidOp
        |> Problem.create

    /// Runs a tool body. A deliberate refusal is a returned `Refused`; an unexpected exception is `Failed`.
    /// Cancellation of the call token and `StoreFailure` keep propagating to the Runtime.
    let guardExecution
        limits
        (cancellation: CancellationToken)
        (body: unit -> Task<CallOutcome<AgentContent option>>)
        : Task<CallOutcome<AgentContent option>> =
        task {
            try
                return! body ()
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException(cancellation))
            | :? StoreFailure as storeFailure -> return raise storeFailure
            // boundary: Tool bodies are an exception boundary; unexpected failure is reported to the model as Failed.
            | unexpected -> return CallOutcome.Failed(failure limits unexpected.Message)
        }
