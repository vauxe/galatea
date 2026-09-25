namespace Galatea.Core

open System

[<RequireQualifiedAccess>]
type ItemAdmission =
    | Reply of itemIndex: int * content: AgentContent
    | Tool of itemIndex: int * call: NativeToolCall
    | RejectedTool of call: NativeToolCall * reason: string
    | Diagnostic of reason: string

module Admission =
    let private validName (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && value.Length <= 256
        && value |> Seq.forall (fun c -> not (Char.IsControl c))

    let source (value: InputSource) =
        if validName value.principal && validName value.channel then
            Ok value
        else
            Error "A bounded principal and channel are required."

    let message limits sourceValue (parts: ContentPart list) =
        source sourceValue
        |> Result.bind (fun _ ->
            AgentContent.tryCreate limits parts
            |> Result.mapError (fun failure -> sprintf "Invalid content: %A" failure))

    let items limits (offered: ToolDeclaration list) (response: TurnResponse) =
        let declarations = offered |> List.map (fun tool -> tool.name) |> Set.ofList

        let conflicting =
            response.items
            |> List.choose (function
                | ModelItem.ToolCall call -> Some call
                | _ -> None)
            |> List.groupBy _.providerCallId
            |> List.choose (fun (id, calls) ->
                if (calls |> List.distinct).Length > 1 then
                    Some id
                else
                    None)
            |> Set.ofList

        let folder (seen, admitted) (index, item) =
            match item with
            | ModelItem.Text content ->
                match ContentPart.validateAll limits (AgentContent.parts content) with
                | Ok() -> seen, ItemAdmission.Reply(index, content) :: admitted
                | Error _ -> seen, ItemAdmission.Diagnostic "Assistant text exceeds content limits." :: admitted
            | ModelItem.Invalid reason -> seen, ItemAdmission.Diagnostic reason :: admitted
            | ModelItem.ToolCall call when not (validName call.providerCallId) ->
                seen, ItemAdmission.Diagnostic "Tool call has no valid provider identity." :: admitted
            | ModelItem.ToolCall call when Set.contains call.providerCallId seen -> seen, admitted
            | ModelItem.ToolCall call ->
                let seen = Set.add call.providerCallId seen

                if Set.contains call.providerCallId conflicting then
                    seen,
                    ItemAdmission.Diagnostic("Conflicting tool identity: " + call.providerCallId)
                    :: admitted
                elif not (validName call.name) || not (Set.contains call.name declarations) then
                    seen,
                    ItemAdmission.RejectedTool(call, "Tool was not offered in this request.")
                    :: admitted
                elif ExactText.utf8ByteLength call.arguments > limits.maxInlineUtf8Bytes then
                    seen,
                    ItemAdmission.RejectedTool(call, "Tool arguments exceed content limits.")
                    :: admitted
                else
                    seen, ItemAdmission.Tool(index, call) :: admitted

        response.items
        |> List.indexed
        |> List.fold folder (Set.empty, [])
        |> snd
        |> List.rev

module Transcript =
    let input (input: Input) =
        match input.kind with
        | InputKind.ToolResult identity
        | InputKind.PendingResult identity -> TranscriptItem.ToolResult(identity, input.content)
        | InputKind.Completion
        | InputKind.Control
        | InputKind.Message
        | InputKind.ContextOnly _
        | InputKind.Continuation
        | InputKind.Presentation
        | InputKind.Summary _ -> TranscriptItem.Input(input.source, input.content)

    let response (items: ItemAdmission list) =
        items
        |> List.choose (function
            | ItemAdmission.Reply(_, content) -> Some(TranscriptItem.AssistantText content)
            | ItemAdmission.Tool(_, call)
            | ItemAdmission.RejectedTool(call, _) -> Some(TranscriptItem.ToolCall call)
            | ItemAdmission.Diagnostic _ -> None)

    let appendInputs history (inputs: Input list) =
        let results, other =
            inputs
            |> List.partition (fun value ->
                match value.kind with
                | InputKind.ToolResult _
                | InputKind.PendingResult _ -> true
                | _ -> false)

        let ordered values =
            values |> List.sortBy (fun (value: Input) -> value.position) |> List.map input

        let presentations, other =
            other |> List.partition (fun input -> input.kind = InputKind.Presentation)

        history @ ordered results @ ordered presentations @ ordered other
