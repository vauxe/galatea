namespace Galatea.App

open System
open System.Threading
open Galatea.Core
open Galatea.Runtime

/// Shape of the `view_image` arguments. Field names are the JSON member names.
module ViewImageArguments =
    type ViewImage = { path: string; detail: string option }

/// Read image content through the configured execution environment.
module internal ViewImageTool =
    let private requestedDetail (value: string option) =
        match value with
        | Some "original" -> Ok ImageDetail.Original
        | None
        | Some "high" -> Ok ImageDetail.High
        | Some _ -> Error "$.detail must be high or original."

    let private parse (call: ToolRequest) =
        StrictJson.decode<ViewImageArguments.ViewImage> (ExactText.value call.arguments)
        |> Result.bind (fun dto -> requestedDetail dto.detail |> Result.map (fun detail -> dto.path, detail))

    let schema =
        """{"type":"object","properties":{"path":{"type":"string","minLength":1},"detail":{"type":"string","enum":["high","original"]}},"required":["path"],"additionalProperties":false}"""

    let description =
        "View an image file in the configured execution environment. Relative paths use the Session working directory. Returns image content. Image detail follows the current Session model and image budget. The unified budget overrides high with original when supported. Unsupported original detail falls back to high. Requires an image-capable model."

    let declaration = ToolContracts.declaration "view_image" description schema

    let summarize (request: ToolRequest) (returned: string option) =
        let generic = CallSummary.generic request returned

        match parse request with
        | Ok(path, _) ->
            { generic with
                action = "View image"
                subject = Some path
                outcome = None }
        | Error _ -> generic

    let create (limits: ContentLimits) (store: Store) environment (configuration: ProviderConfiguration) =
        let problem message =
            Content.text limits (UnicodeText.prefixUtf8Bytes 1024L message)
            |> Result.defaultWith invalidOp
            |> Problem.create

        let maximumImageBytes = int (min 8_388_608L limits.maxReferencedBytes)

        let retain detail bytes =
            let retained =
                // The file was read; content that is not a usable image is a failed read, not a refusal.
                ImagePreparation.tryValidate bytes
                |> Result.mapError (fun reason -> CallOutcome.Failed(problem reason))
                |> Result.bind (fun media ->
                    store.RetainContent(limits.maxReferencedBytes, media, None, bytes)
                    |> Result.mapError (fun reason -> CallOutcome.Failed(problem reason)))
                |> Result.bind (fun reference ->
                    AgentContent.tryCreate limits [ ContentPart.Image(reference, detail) ]
                    |> Result.mapError (fun error -> CallOutcome.Failed(problem error.Message)))

            match retained with
            | Ok content -> CallOutcome.Returned(Some content)
            | Error outcome -> outcome

        { declaration = declaration
          summarize = summarize
          prepare =
            fun _ call ->
                Ok
                    { resources = CallResources.execution None
                      run =
                        fun (context: OperationContext) cancellation ->
                            ToolContracts.guardExecution limits cancellation (fun () ->
                                task {
                                    let imageInput, _ = ModelCapabilities.image configuration context.binding.model

                                    if not imageInput then
                                        return
                                            CallOutcome.Refused(
                                                problem
                                                    "view_image is not allowed because the selected model does not support image inputs."
                                            )
                                    else
                                        match parse call with
                                        | Error message -> return CallOutcome.Refused(problem message)
                                        | Ok(requested, requestedDetail) ->
                                            let detail =
                                                ImageDetailPolicy.resolve
                                                    (ModelCapabilities.imageDetailPolicy
                                                        configuration
                                                        context.binding.model)
                                                    requestedDetail

                                            let! result =
                                                ExecutionEnvironment.readFile
                                                    environment
                                                    context.binding.workingDirectory
                                                    requested
                                                    maximumImageBytes
                                                    cancellation

                                            match result with
                                            | Error(CommandFailure.Refused message) ->
                                                return CallOutcome.Refused(problem message)
                                            | Error(CommandFailure.Indeterminate message) ->
                                                return CallOutcome.Failed(problem message)
                                            | Ok bytes -> return retain detail bytes
                                }) } }
