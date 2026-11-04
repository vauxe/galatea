namespace Galatea.App

open System
open System.Threading
open Galatea.Core
open Galatea.Runtime

/// Read image content through the configured execution environment.
module internal ViewImageTool =
    let create (limits: ContentLimits) (store: Store) environment (configuration: ProviderConfiguration) =
        let problem message =
            Content.text limits (UnicodeText.prefixUtf8Bytes 1024L message)
            |> Result.defaultWith invalidOp
            |> Problem.create

        let maximumImageBytes = int (min 8_388_608L limits.maxReferencedBytes)

        let schema =
            """{"type":"object","properties":{"path":{"type":"string","minLength":1},"detail":{"type":"string","enum":["high","original"]}},"required":["path"],"additionalProperties":false}"""

        let description =
            "View an image file in the configured execution environment. Relative paths use the Session working directory. Returns image content. Image detail follows the current Session model and image budget. The unified budget overrides high with original when supported. Unsupported original detail falls back to high. Requires an image-capable model."

        let declaration = ToolContracts.declaration "view_image" description schema
        let arguments = ToolContracts.objectArguments declaration

        { declaration = declaration
          resources = fun _ _ -> Ok(CallResources.execution None)
          execute =
            fun (context: OperationContext) call cancellation ->
                task {
                    try
                        let imageInput, _ = ModelCapabilities.image configuration context.binding.model

                        if not imageInput then
                            invalidOp
                                "view_image is not allowed because the selected model does not support image inputs."

                        let root = arguments call.arguments |> Result.defaultWith invalidOp
                        let requested = root.GetProperty("path").GetString() |> nonNull

                        let requestedDetail =
                            match JsonValue.optionalString root "detail" with
                            | Some "original" -> ImageDetail.Original
                            | None
                            | Some "high" -> ImageDetail.High
                            | Some _ -> invalidOp "view_image.detail only supports high or original."

                        let detail =
                            ImageDetailPolicy.resolve
                                (ModelCapabilities.imageDetailPolicy configuration context.binding.model)
                                requestedDetail

                        let! result =
                            ExecutionEnvironment.readFile
                                environment
                                context.binding.workingDirectory
                                requested
                                maximumImageBytes
                                cancellation

                        match result with
                        | Error(CommandFailure.Refused message) -> return CallOutcome.Refused(problem message)
                        | Error(CommandFailure.Indeterminate message) -> return CallOutcome.Failed(problem message)
                        | Ok bytes ->
                            try
                                let media = ImagePreparation.validate bytes

                                let reference =
                                    store.RetainContent(limits.maxReferencedBytes, media, None, bytes)
                                    |> Result.defaultWith invalidOp

                                let content =
                                    AgentContent.tryCreate limits [ ContentPart.Image(reference, detail) ]
                                    |> Result.mapError _.Message
                                    |> Result.defaultWith invalidOp

                                return CallOutcome.Returned(Some content)
                            with
                            | :? StoreFailure as failure -> return raise failure
                            | failure -> return CallOutcome.Failed(problem failure.Message)
                    with
                    | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                        return raise (OperationCanceledException(cancellation))
                    | :? StoreFailure as failure -> return raise failure
                    | failure -> return CallOutcome.Refused(problem failure.Message)
                } }
