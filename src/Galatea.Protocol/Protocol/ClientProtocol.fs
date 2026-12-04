namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Client encoding and notification decoding for the shared client protocol.
module ClientProtocol =
    let encode (request: Request) = HostJson.serialize request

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
            match memberText HostJson.tag with
            | Some("btw" | "history" | "sessions" | "settings" | "capabilities" | "renamed" | "subscribed" | "host_status" | "deleted" | "profile" | "group_preset" | "group" | "worktree") ->
                memberText "id"
            | _ -> None
        else
            None

    /// Decodes one notification line. A malformed query reply reports its error to the waiting request.
    let decode maximumBytes (line: string) : Result<Notification, string> =
        RequestChecks.parseLine
            maximumBytes
            "Notification is not valid UTF-8 text."
            "Notification exceeds its byte limit."
            line
        |> Result.bind (fun document ->
            use document = document
            let root = document.RootElement

            let decoded =
                HostJson.decode<Notification> root
                |> Result.bind (function
                    | Notification.Group(_, GroupReply.Listed(groups, Some cursor)) as notification ->
                        result {
                            let! _ = RequestChecks.identity "$.next_cursor" cursor
                            do! check (not groups.IsEmpty) "A continued group page requires an entry."
                            return notification
                        }
                    | Notification.Capabilities(id, page) ->
                        CapabilityPage.validate page
                        |> Result.map (fun page -> Notification.Capabilities(id, page))
                    | Notification.TurnFinished(session, input) as notification ->
                        result {
                            let! _ = RequestChecks.identity "$.session" session
                            let! _ = RequestChecks.identity "$.input" input
                            return notification
                        }
                    | notification -> Ok notification)

            match decoded with
            | Ok notification -> Ok notification
            | Error text ->
                match replyId root with
                | Some id ->
                    Ok(
                        Notification.Problem
                            {
                                id = Some id
                                session = None
                                code = ProblemCode.InvalidRequest
                                text = text
                            }
                    )
                | None -> Error text)
