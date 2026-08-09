namespace Galatea.App

open System
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Galatea.Core

module ProviderProtocol =

    type ProviderPosition = ProviderPosition of int64

    [<Struct>]
    type ModelTurnId = private ModelTurnId of string

    module ModelTurnId =
        let position (ProviderPosition value) =
            ModelTurnId("position:" + value.ToString(Globalization.CultureInfo.InvariantCulture))

        let fromIdentity value =
            if String.IsNullOrWhiteSpace value then
                invalidArg (nameof value) "provider turn identity must not be blank"

            ModelTurnId("identity:" + value)

    type Principal = Principal of string
    type Digest = Digest of string
    type CatalogRevision = CatalogRevision of string
    type ModelIdentity = ModelIdentity of string
    type ToolName = ToolName of string
    type ToolArgs = ToolArgs of string
    type ToolCallId = ToolCallId of ProviderPosition * int

    type BlobRef =
        { hash: string
          mediaType: string
          byteLength: int64 }

    type ContentStore =
        { put: string -> byte[] -> Task<BlobRef>
          get: BlobRef -> Task<byte[] option>
          find: string -> Task<(BlobRef * byte[]) option> }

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

    type ToolContractRef =
        { name: ToolName
          contractDigest: Digest }

    type ToolCall =
        { id: ToolCallId
          contract: ToolContractRef
          args: ToolArgs }

    let private digest text =
        text
        |> Utf8.encode
        |> SHA256.HashData
        |> Convert.ToHexString
        |> _.ToLowerInvariant()
        |> Digest

    type ToolDefinition =
        { tool: ToolName
          description: string
          schema: string option }

        member this.contract =
            let (ToolName name) = this.tool

            { name = this.tool
              contractDigest =
                Canonical.fields [ name; this.description; Canonical.optional this.schema ]
                |> digest }

    type ToolCatalogView =
        { revision: CatalogRevision
          tools: ToolDefinition list }

    module ToolCatalog =
        let create tools =
            let ordered =
                tools
                |> List.sortBy (fun tool ->
                    let (ToolName name) = tool.tool
                    let (Digest contract) = tool.contract.contractDigest
                    name, contract)

            let revision =
                ordered
                |> List.map (fun tool ->
                    let (ToolName name) = tool.tool
                    let (Digest contract) = tool.contract.contractDigest
                    Canonical.fields [ name; contract ])
                |> Canonical.fields
                |> digest

            let (Digest value) = revision

            { revision = CatalogRevision value
              tools = ordered }

    type ToolRefusal = { code: string; detail: string }

    type EffectAttemptStage =
        | Dispatched
        | ResponseReceived
        | Cleanup

    type EffectUncertainty =
        { stage: EffectAttemptStage
          code: string
          detail: string
          evidence: BlobRef option }

    type ToolReturn = { content: ContentPart list }

    type ToolOutcome =
        | Returned of ToolReturn
        | Refused of ToolRefusal
        | Uncertain of EffectUncertainty

    module ToolOutcome =
        let project =
            function
            | Returned returned -> returned.content
            | Refused refusal -> [ Text("refused — " + refusal.code + " — " + refusal.detail) ]
            | Uncertain uncertainty -> [ Text("uncertain — " + uncertainty.code + " — " + uncertainty.detail) ]

    type MessageRole =
        | User of Principal
        | Agent
        | Tool

    [<RequireQualifiedAccess>]
    type MessagePart =
        | Content of ContentPart
        | ToolCall of ToolCall
        | ToolResult of ToolCallId * ToolOutcome

    type Message =
        { source: ProviderPosition option
          role: MessageRole
          content: MessagePart list
          artifact: string option }

    type ModelFrame =
        { system: ContentPart list
          recent: Message list
          catalog: ToolCatalogView
          turn: ModelTurnId option }

    type AuthorityRevision = AuthorityRevision of string

    type ProviderBinding =
        { identity: ModelIdentity
          provider: string
          endpoint: string
          credentialPrincipal: string
          authorityRevision: AuthorityRevision }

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

    type ModelClient =
        { binding: ProviderBinding
          respond: ModelFrame -> CancellationToken -> Task<ModelResponse> }
