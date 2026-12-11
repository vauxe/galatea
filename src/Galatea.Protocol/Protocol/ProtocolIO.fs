namespace Galatea.Protocol

open System
open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module Protocol =
    let private readId =
        function
        | ValueSome(value: JsonElement) when value.ValueKind = JsonValueKind.String ->
            StrictJson.text value
            |> ofOption "$.id must be valid text."
            |> Result.bind (RequestChecks.identity "$.id")
        | ValueSome _ -> Error "$.id has the wrong value type"
        | ValueNone -> Error "$.id is required"

    let private problem id text =
        Error
            {
                owner = ProblemOwner.ofRequest id
                code = ProblemCode.InvalidRequest
                text = text
            }

    /// Recover a unique correlation ID when decoding a request fails.
    let private decodeRoot (root: JsonElement) =
        if root.ValueKind <> JsonValueKind.Object then
            problem None "$ must be an object"
        else
            match JsonCodec.decode FrameCodec.request root with
            | Ok request -> Ok request
            | Error failure ->
                match StrictJson.uniqueProperty "id" root |> Result.bind readId with
                | Error text -> problem None text
                | Ok id -> problem (Some id) (string failure)

    let private decodeLine parse maximumBytes line =
        match parse maximumBytes "Input is not valid UTF-8 text." "Input line exceeds its byte limit." line with
        | Error detail -> problem None detail
        | Ok(document: JsonDocument) ->
            use document = document
            decodeRoot document.RootElement

    let decode maximumBytes line =
        decodeLine RequestChecks.parseLine maximumBytes line

    /// Validate and decode a UTF-8 request frame.
    let internal decodeUtf8 maximumBytes line =
        decodeLine RequestChecks.parseUtf8Line maximumBytes line

    let encode = JsonCodec.encodeToString FrameCodec.server
    let encodeStatus = JsonCodec.encodeToString ProtocolCodecs.hostStatusSnapshot
    let encodeWorktreeReply = JsonCodec.encodeToString ProtocolCodecs.worktreeReply

    let internal withLineEnding (payload: ReadOnlyMemory<byte>) =
        let bytes = GC.AllocateUninitializedArray<byte>(payload.Length + 1)
        payload.Span.CopyTo(bytes)
        bytes[payload.Length] <- 10uy
        ReadOnlyMemory bytes

/// Client encoding and notification decoding for the shared client protocol.
module ClientProtocol =
    let encode (request: Request) =
        JsonCodec.encodeToString FrameCodec.request request

    let internal encodeUtf8 = JsonCodec.encodeToMemory FrameCodec.request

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

    let private replyId root =
        if StrictJson.tryTextProperty "type" root = Some "reply" then
            StrictJson.tryTextProperty "id" root
            |> Option.filter (RequestChecks.identity "$.id" >> Result.isOk)
        else
            None

    let private unsupportedVersion root =
        StrictJson.tryProperty "v" root
        |> Option.bind StrictJson.tryInt32
        |> Option.filter ((<>) FrameCodec.version)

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

    let private readLine parse maximumBytes line =
        parse maximumBytes "ServerFrame is not valid UTF-8 text." "ServerFrame exceeds its byte limit." line
        |> Result.mapError ClientReadError.Connection
        |> Result.bind (fun (document: JsonDocument) ->
            use document = document
            let root = document.RootElement

            JsonCodec.decode FrameCodec.server root
            |> Result.mapError string
            |> Result.bind (function
                | notification when not (Response.consistent notification) ->
                    Error "Conflicting targets in host frame."
                | notification -> Ok notification)
            |> Result.mapError (readError root))

    /// Decodes one notification line. A malformed query reply reports its error to the waiting request.
    let internal readFrame maximumBytes line =
        readLine RequestChecks.parseLine maximumBytes line

    /// Validate and decode a UTF-8 server frame.
    let internal readFrameUtf8 maximumBytes line =
        readLine RequestChecks.parseUtf8Line maximumBytes line
