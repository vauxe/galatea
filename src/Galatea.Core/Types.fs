namespace Galatea.Core

open System
open System.Security.Cryptography
open System.Text

type Instant = Instant of int64
type SemanticSeq = SemanticSeq of int64
type InputId = InputId of string
type Principal = Principal of string
type Digest = Digest of string
type Revision = Revision of string
type ModelIdentity = ModelIdentity of string
type ToolName = ToolName of string
type Args = Args of string
type ToolCallId = ToolCallId of SemanticSeq * int

type BlobRef =
    { hash: string
      mediaType: string
      byteLength: int64 }

type ContentPart =
    | Text of string
    | Image of BlobRef

type ToolContractRef =
    { name: ToolName
      contractDigest: Digest }

module Canonical =
    let fields (values: string list) =
        values
        |> List.map (fun value ->
            value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ":"
            + value)
        |> String.concat ""

    let optional value =
        match value with
        | None -> fields [ "none" ]
        | Some present -> fields [ "some"; present ]

type ToolDefinition =
    { tool: ToolName
      description: string
      schema: string option }

    member this.contract =
        let (ToolName nameText) = this.tool

        let material =
            Canonical.fields [ nameText; this.description; Canonical.optional this.schema ]

        { name = this.tool
          contractDigest =
            SHA256.HashData(Encoding.UTF8.GetBytes material)
            |> Array.map (fun value -> value.ToString "x2")
            |> String.concat ""
            |> Digest }

type ToolCatalogView =
    { revision: Revision
      tools: ToolDefinition list }

module private ContentAddress =
    let digest (text: string) =
        SHA256.HashData(Encoding.UTF8.GetBytes text)
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""
        |> Digest

module ToolDefinition =
    let create (name: ToolName) (description: string) (schema: string option) =
        { tool = name
          description = description
          schema = schema }

module ToolCatalog =
    let create (tools: ToolDefinition list) =
        let ordered =
            tools
            |> List.sortBy (fun tool ->
                let (ToolName name) = tool.tool
                let (Digest digest) = tool.contract.contractDigest
                name, digest)

        let material =
            ordered
            |> List.map (fun tool ->
                let (ToolName name) = tool.tool
                let (Digest digest) = tool.contract.contractDigest
                Canonical.fields [ name; digest ])
            |> Canonical.fields

        let (Digest revision) = ContentAddress.digest material

        { revision = Revision revision
          tools = ordered }

type TurnRef =
    { basedOn: SemanticSeq
      frameDigest: Digest
      model: ModelIdentity
      catalogRevision: Revision }

[<RequireQualifiedAccess>]
type ReplyPart =
    | ReplyContent of ContentPart
    | ToolCall of ToolCallId * ToolContractRef * Args

type Refusal = { code: string; detail: string }

type EffectStage =
    | AttemptOpened
    | Dispatched
    | ResponseReceived
    | Cleanup

type Uncertainty =
    { stage: EffectStage
      code: string
      detail: string
      evidence: BlobRef option }

type ToolOutcome =
    | Returned of ContentPart list
    | Refused of Refusal
    | Uncertain of Uncertainty

module ToolOutcome =
    let refused code detail =
        Refused { code = code; detail = detail }

    let refusalText (refusal: Refusal) =
        if String.IsNullOrWhiteSpace refusal.code then
            refusal.detail
        elif String.IsNullOrWhiteSpace refusal.detail then
            refusal.code
        else
            refusal.code + " — " + refusal.detail

    let private stageText =
        function
        | AttemptOpened -> "attempt_opened"
        | Dispatched -> "dispatched"
        | ResponseReceived -> "response_received"
        | Cleanup -> "cleanup"

    let project =
        function
        | Returned parts -> parts
        | Refused refusal -> [ Text("refused — " + refusalText refusal) ]
        | Uncertain uncertainty ->
            [ Text(
                  sprintf
                      "uncertain — stage=%s code=%s detail=%s"
                      (stageText uncertainty.stage)
                      uncertainty.code
                      uncertainty.detail
              ) ]
            @ (uncertainty.evidence
               |> Option.toList
               |> List.map (fun evidence ->
                   if evidence.mediaType.StartsWith("image/", StringComparison.Ordinal) then
                       Image evidence
                   else
                       Text(
                           sprintf
                               "evidence — blob=%s mediaType=%s bytes=%d"
                               evidence.hash
                               evidence.mediaType
                               evidence.byteLength
                       )))

type Event =
    | Input of InputId * Principal * ContentPart list
    | Reply of TurnRef * ReplyPart list
    | ToolResolved of ToolCallId * ToolOutcome

type Command = CallTool of ToolCallId * ToolContractRef * Args

type Role =
    | User of Principal
    | Agent
    | Tool

type MessagePart =
    | MessageContent of ContentPart
    | PresentedCall of ToolCallId * ToolContractRef * Args
    | PresentedResult of ToolCallId * ToolOutcome

type Message =
    { source: SemanticSeq option
      role: Role
      content: MessagePart list
      artifact: string option }

type Genesis =
    { constitution: ContentPart list
      pinned: ContentPart list }

type Budget = { chars: int }

type Prompt =
    { system: ContentPart list
      recent: Message list
      catalog: ToolCatalogView
      basedOn: SemanticSeq
      frameDigest: Digest }

type FrameOverflow =
    { budgetChars: int; requiredChars: int }

type Assembly =
    | Fit of Prompt
    | Overflow of FrameOverflow

type PendingCall =
    { id: ToolCallId
      contract: ToolContractRef
      args: Args }

type State =
    { head: SemanticSeq
      pendingToolCalls: PendingCall list
      callOwed: bool }

    member this.active = this.callOwed || not (List.isEmpty this.pendingToolCalls)

module State =
    let initial =
        { head = SemanticSeq 0L
          pendingToolCalls = []
          callOwed = false }
