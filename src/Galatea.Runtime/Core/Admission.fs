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
        match value with
        | InputSource.Runtime name when not (validName name) -> Error "A Runtime source requires a bounded name."
        | _ -> Ok value

    let message limits sourceValue (parts: ContentPart list) =
        source sourceValue
        |> Result.bind (fun _ ->
            AgentContent.tryCreate limits parts
            |> Result.mapError (fun failure -> sprintf "Invalid content: %A" failure))

    /// Bound the complete neutral response before admitting any item or retaining its payload.
    let response limits (value: TurnResponse) =
        match ContentPart.validateAll limits [] with
        | Error error -> Error error.Message
        | Ok() when List.tryItem limits.maxParts value.items |> Option.isSome ->
            Error "Model response exceeds the item count limit."
        | Ok() ->
            let parts = ResizeArray<ContentPart>()
            let mutable failure = None

            let add part =
                if parts.Count >= limits.maxParts then
                    failure <- Some "Model response exceeds the aggregate content part limit."
                elif failure.IsNone then
                    parts.Add part

            let addText text =
                if failure.IsNone then
                    match ExactText.tryCreate limits.maxInlineUtf8Bytes text with
                    | Ok text -> add (ContentPart.Text text)
                    | Error error -> failure <- Some error.Message

            for item in value.items do
                if failure.IsNone then
                    match item with
                    | ModelItem.Text body ->
                        AgentContent.parts body
                        |> Seq.truncate (int (min (int64 limits.maxParts + 1L) (int64 Int32.MaxValue)))
                        |> Seq.iter add
                    | ModelItem.ToolCall call ->
                        if call.providerCallId.Length > 256 || call.name.Length > 256 then
                            failure <- Some "Model response exceeds the tool name or identity limit."
                        else
                            add (ContentPart.Text call.arguments)
                    | ModelItem.Invalid reason -> addText reason

            value.visibleReasoning |> Option.iter addText

            match failure with
            | Some reason -> Error reason
            | None ->
                ContentPart.validateAll limits (List.ofSeq parts)
                |> Result.mapError (fun error -> "Model response exceeds aggregate content limits: " + error.Message)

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
        | InputKind.ToolResult identity -> TranscriptItem.ToolResult(identity, input.content)
        | InputKind.Observation
        | InputKind.Notice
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

    let responseIndices (output: TurnResponse) (items: ItemAdmission list) =
        items
        |> List.choose (function
            | ItemAdmission.Reply(index, _)
            | ItemAdmission.Tool(index, _) -> Some index
            | ItemAdmission.RejectedTool(call, _) ->
                output.items |> List.findIndex ((=) (ModelItem.ToolCall call)) |> Some
            | ItemAdmission.Diagnostic _ -> None)

    let orderedInputs (inputs: Input list) =
        inputs
        |> List.sortBy (fun value ->
            let rank =
                match value.kind with
                | InputKind.ToolResult _ -> 0
                | InputKind.Presentation -> 1
                | _ -> 2

            rank, value.position)

    let appendInputs history inputs =
        history @ (orderedInputs inputs |> List.map input)
