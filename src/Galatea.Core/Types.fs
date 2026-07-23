namespace Galatea.Core

open System
open System.Security.Cryptography
open System.Text

// Galatea-owned text serialization and length contracts use strict UTF-8. Keeping the primitive here gives Core one
// pure, deterministic representation for identities and frame measurement, independent of runtime string storage.
module Utf8 =
    let private strict = UTF8Encoding(false, true)

    let byteCount (value: string) = strict.GetByteCount value
    let encode (value: string) = strict.GetBytes value
    let decode (value: byte[]) = strict.GetString value

type Instant = Instant of int64
type SemanticSeq = SemanticSeq of int64
type Principal = Principal of string
type Digest = Digest of string
type CatalogRevision = CatalogRevision of string
type ModelIdentity = ModelIdentity of string
type ToolName = ToolName of string
type ToolArgs = ToolArgs of string
type ToolCallId = ToolCallId of SemanticSeq * int

module Principal =

    // This is a semantic identifier, not a display name or an authentication claim. Bounding its UTF-8 representation
    // makes future Input framing finite without prescribing adapter authentication evidence.
    let maxUtf8Bytes = 256

    let isValid (Principal value) =
        not (String.IsNullOrEmpty value)
        && try
            Utf8.byteCount value <= maxUtf8Bytes
           with :? EncoderFallbackException ->
               false

type ElisionCut =
    { first: SemanticSeq
      last: SemanticSeq }

type BlobRef =
    { hash: string
      mediaType: string
      byteLength: int64 }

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

module Canonical =
    let fields (values: string list) =
        values
        |> List.map (fun value ->
            Utf8.byteCount(value).ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ":"
            + value)
        |> String.concat ""

    let optional value =
        match value with
        | None -> fields [ "none" ]
        | Some present -> fields [ "some"; present ]

module internal ContentAddress =
    let digest (text: string) =
        SHA256.HashData(Utf8.encode text)
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""
        |> Digest

type ToolDefinition =
    { tool: ToolName
      description: string
      schema: string option }

    member this.contract =
        let (ToolName nameText) = this.tool

        let material =
            Canonical.fields [ nameText; this.description; Canonical.optional this.schema ]

        { name = this.tool
          contractDigest = ContentAddress.digest material }

type ToolCatalogView =
    { revision: CatalogRevision
      tools: ToolDefinition list }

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

        { revision = CatalogRevision revision
          tools = ordered }

[<RequireQualifiedAccess>]
type ReplyPart =
    | Content of ContentPart
    | ToolCall of ToolContractRef * ToolArgs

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
    let returned content = Returned { content = content }

    let refused code detail =
        Refused { code = code; detail = detail }

    let refusalText (refusal: ToolRefusal) =
        if String.IsNullOrWhiteSpace refusal.code then
            refusal.detail
        elif String.IsNullOrWhiteSpace refusal.detail then
            refusal.code
        else
            refusal.code + " — " + refusal.detail

    let private stageText =
        function
        | Dispatched -> "dispatched"
        | ResponseReceived -> "response_received"
        | Cleanup -> "cleanup"

    let project =
        function
        | Returned returned -> returned.content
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
                       Referenced
                           { blob = evidence
                             preview = "uncertainty evidence" }))

type Event =
    | Input of Principal * ContentPart list
    | Reply of ReplyPart list
    | ToolResolved of ToolCallId * ToolOutcome

type MessageRole =
    | User of Principal
    | Agent
    | Tool

[<RequireQualifiedAccess>]
type MessagePart =
    | Content of ContentPart
    | ToolCall of ToolCall
    | ToolResult of ToolCallId * ToolOutcome

module ReplyPart =
    let project replySequence parts =
        parts
        |> List.mapFold
            (fun callIndex part ->
                match part with
                | ReplyPart.Content content -> MessagePart.Content content, callIndex
                | ReplyPart.ToolCall(contract, args) ->
                    let call: ToolCall =
                        { id = ToolCallId(replySequence, callIndex)
                          contract = contract
                          args = args }

                    MessagePart.ToolCall call, callIndex + 1)
            0
        |> fst

    let calls replySequence parts =
        project replySequence parts
        |> List.choose (function
            | MessagePart.ToolCall call -> Some call
            | MessagePart.Content _
            | MessagePart.ToolResult _ -> None)

type Message =
    { source: SemanticSeq option
      role: MessageRole
      content: MessagePart list
      artifact: string option }

type Genesis = { constitution: ContentPart list }

type StandingMaterial = StandingMaterial of ContentPart list

type FrameBudget = { units: int }

type ModelFrame =
    { system: ContentPart list
      elision: ElisionCut option
      recent: Message list
      catalog: ToolCatalogView
      basedOn: SemanticSeq
      frameDigest: Digest }

type FrameOverflow =
    { budgetUnits: int64
      requiredUnits: int64 }

type Assembly =
    | Fit of ModelFrame
    | Overflow of FrameOverflow

type Phase =
    | Rest
    | ModelDue
    | ToolsDue of current: ToolCall * remaining: ToolCall list

type State = { head: SemanticSeq; phase: Phase }

module State =
    let initial = { head = SemanticSeq 0L; phase = Rest }
