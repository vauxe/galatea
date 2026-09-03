namespace Galatea.App

open System
open System.Threading
open System.Threading.Tasks
open Galatea.Core

module ProviderProtocol =

    [<Struct>]
    type ModelTurnId = private ModelTurnId of string

    module ModelTurnId =
        let fromIdentity value =
            if String.IsNullOrWhiteSpace value then
                invalidArg (nameof value) "provider turn identity must not be blank"

            ModelTurnId("identity:" + value)

    [<Struct>]
    type Principal = private Principal of string

    module Principal =
        let create value =
            if String.IsNullOrWhiteSpace value then
                invalidArg (nameof value) "provider principal must not be blank"

            Principal value

        let value (Principal value) = value

    type ToolName = ToolName of string
    type ToolArgs = ToolArgs of string

    type BlobRef =
        { hash: string
          mediaType: string
          byteLength: int64 }

    type BlobReader = BlobRef -> Task<byte[] option>

    type ContentRef = { blob: BlobRef; preview: string }

    module ContentRef =
        let render reference =
            let prefix =
                if String.IsNullOrEmpty reference.preview then
                    ""
                else
                    reference.preview + "\n"

            sprintf
                "%s…[exact content: blob %s, %s, %d bytes]"
                prefix
                reference.blob.hash
                reference.blob.mediaType
                reference.blob.byteLength

    type ContentPart =
        | Text of string
        | Image of BlobRef
        | Referenced of ContentRef

    module ContentPart =
        let render =
            function
            | Text text -> text
            | Image blob -> sprintf "[image %s %s %d]" blob.hash blob.mediaType blob.byteLength
            | Referenced reference -> ContentRef.render reference

    type ToolDefinition =
        { tool: ToolName
          description: string
          schema: string option }

    type MessageRole =
        | User of Principal
        | Agent

    type Message =
        { role: MessageRole
          content: ContentPart list }

    type ModelFrame =
        { system: ContentPart list
          recent: Message list
          tools: ToolDefinition list
          turn: ModelTurnId option }

    type ModelToolRequest = { tool: ToolName; args: ToolArgs }

    type ModelResponsePart =
        | ModelContent of ContentPart
        | ModelToolCall of ModelToolRequest

    type ModelUsage =
        { totalInputTokens: int64
          outputTokens: int64
          cacheReadTokens: int64
          cacheWriteTokens: int64 }

    [<RequireQualifiedAccess>]
    type ModelTermination =
        | Complete
        | OutputLimit

    type ModelResponse =
        { parts: ModelResponsePart list
          artifact: string option
          termination: ModelTermination
          usage: ModelUsage option }

    module ModelResponse =
        let ofParts parts artifact =
            { parts = parts
              artifact = artifact
              termination = ModelTermination.Complete
              usage = None }

        let withTermination termination response =
            { response with
                termination = termination }

        let withUsage usage response = { response with usage = Some usage }

    [<RequireQualifiedAccess>]
    type ModelCallOutcome =
        | Returned of ModelResponse
        | Refused of detail: string
        | Failed of detail: string
        | RetryAfter of delay: TimeSpan * detail: string
        | Indeterminate of detail: string

    type ModelClient =
        { adapter: string
          respond: ModelFrame -> CancellationToken -> Task<ModelCallOutcome> }

    module internal ProviderFailure =

        exception InvalidResponse of string

        let invalidResponse detail = raise (InvalidResponse detail)
