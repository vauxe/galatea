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

    let private replyId (root: JsonElement) =
        let memberText name =
            match StrictJson.uniqueProperty name root with
            | Ok(ValueSome value) -> StrictJson.text value
            | _ -> None

        if root.ValueKind = JsonValueKind.Object then
            if memberText "type" = Some "reply" then
                memberText "id" |> Option.filter (RequestChecks.identity "$.id" >> Result.isOk)
            else
                None
        else
            None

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

            let decoded =
                JsonCodec.decode FrameCodec.server root
                |> Result.mapError string
                |> Result.bind (function
                    | ServerFrame.Reply(HostReply.Group(_, GroupReply.Listed(groups, Some cursor))) as notification ->
                        result {
                            let! _ = RequestChecks.identity "$.next_cursor" cursor
                            do! check (not groups.IsEmpty) "A continued group page requires an entry."
                            return notification
                        }
                    | ServerFrame.Reply(HostReply.Capabilities(id, page)) ->
                        CapabilityPage.validate page
                        |> Result.map (fun page -> ServerFrame.Reply(HostReply.Capabilities(id, page)))
                    | notification when not (Response.consistent notification) ->
                        Error "Conflicting targets in host frame."
                    | notification -> Ok notification)

            let legacyField key =
                if
                    root.ValueKind = JsonValueKind.Object
                    && StrictJson.uniqueProperty "v" root = Ok ValueNone
                then
                    match StrictJson.uniqueProperty key root with
                    | Ok(ValueSome value) -> StrictJson.text value
                    | _ -> None
                else
                    None

            match decoded with
            | Error _ when legacyField "kind" = Some "host" || legacyField "kind" = Some "problem" ->
                let reason =
                    match StrictJson.uniqueProperty "problem" root with
                    | Ok(ValueSome body) when body.ValueKind = JsonValueKind.Object ->
                        match StrictJson.uniqueProperty "text" body with
                        | Ok(ValueSome value) -> StrictJson.text value
                        | _ -> None
                    | _ -> legacyField "text"

                let reason = reason |> Option.map ((+) " ") |> Option.defaultValue ""

                Error(
                    ClientReadError.Connection(
                        "Protocol version mismatch: the running host speaks v1 and this client requires v2."
                        + reason
                        + " Stop the old host before reconnecting."
                    )
                )
            | Ok notification -> Ok notification
            | Error text ->
                match replyId root with
                | Some id -> Error(ClientReadError.InvalidReply(id, text))
                | None -> Error(ClientReadError.Connection text))

    /// Presents a correlated decode failure as a diagnostic frame for standalone protocol inspection.
    let decode maximumBytes line =
        match readFrame maximumBytes line with
        | Error(ClientReadError.InvalidReply(id, text)) ->
            Ok(
                ServerFrame.Problem
                    {
                        owner = ProblemOwner.Request id
                        code = ProblemCode.InvalidRequest
                        text = text
                    }
            )
        | result -> result |> Result.mapError _.text
