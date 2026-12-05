namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Client encoding and notification decoding for the shared client protocol.
module ClientProtocol =
    let encode (request: Request) =
        JsonCodec.encodeToString FrameCodec.request request

    let internal matchesTextRange (range: HistoryRange) total (slice: RecordTextSlice) =
        slice.range_start = range.offset
        && slice.range_end >= range.offset
        && slice.range_end <= slice.total_bytes
        && (total |> Option.forall ((=) slice.total_bytes))
        && slice.range_end - range.offset <= int64 range.maximumBytes
        && (RequestChecks.utf8Length slice.text
            |> Option.exists (fun length -> int64 length = slice.range_end - range.offset))
        && slice.complete = (slice.range_end = slice.total_bytes)
        && (slice.complete || slice.range_end > range.offset)

    let private property name (root: JsonElement) =
        if root.ValueKind = JsonValueKind.Object then
            match StrictJson.uniqueProperty name root with
            | Ok(ValueSome value) -> Some value
            | _ -> None
        else
            None

    let private textProperty name root =
        property name root |> Option.bind StrictJson.text

    let private replyId root =
        if textProperty "type" root = Some "reply" then
            textProperty "id" root
            |> Option.filter (RequestChecks.identity "$.id" >> Result.isOk)
        else
            None

    let private unsupportedVersion root =
        match property "v" root with
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, version when version <> FrameCodec.version -> Some version
            | _ -> None
        | _ -> None

    let private readError root text =
        match unsupportedVersion root with
        | Some version ->
            ClientReadError.Connection(
                $"Protocol version mismatch: the running host speaks v{version} and this client requires v{FrameCodec.version}."
                + " Stop the old host before reconnecting."
            )
        | None ->
            match replyId root with
            | Some id -> ClientReadError.InvalidReply(id, text)
            | None -> ClientReadError.Connection text

    /// Decodes one notification line. A malformed query reply reports its error to the waiting request.
    let internal readFrame maximumBytes (line: string) =
        RequestChecks.parseLine
            maximumBytes
            "ServerFrame is not valid UTF-8 text."
            "ServerFrame exceeds its byte limit."
            line
        |> Result.mapError ClientReadError.Connection
        |> Result.bind (fun document ->
            use document = document
            let root = document.RootElement

            JsonCodec.decode FrameCodec.server root
            |> Result.mapError string
            |> Result.bind (function
                | notification when not (Response.consistent notification) ->
                    Error "Conflicting targets in host frame."
                | notification -> Ok notification)
            |> Result.mapError (readError root))
