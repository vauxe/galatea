namespace Galatea.Protocol

open System.Text.Json
open Galatea.App.Common

/// Client encoding and notification decoding for the shared client protocol.
module ClientProtocol =
    let encode (request: Request) = HostJson.serialize request

    let private replyId (root: JsonElement) =
        let memberText name =
            match
                root.EnumerateObject()
                |> Seq.filter (fun prop -> prop.NameEquals(name: string))
                |> Seq.toList
            with
            | [ prop ] -> StrictJson.text prop.Value
            | _ -> None

        if root.ValueKind = JsonValueKind.Object then
            match memberText HostJson.tag with
            | Some("btw" | "history" | "sessions" | "settings" | "capabilities" | "renamed" | "subscribed" | "host_status" | "deleted" | "profile" | "channel") ->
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
                    | Notification.Capabilities(id, page) ->
                        CapabilityPage.validate page
                        |> Result.map (fun page -> Notification.Capabilities(id, page))
                    | notification -> Ok notification)

            match decoded with
            | Ok notification -> Ok notification
            | Error text ->
                match replyId root with
                | Some id ->
                    Ok(
                        Notification.Problem
                            { id = Some id
                              session = None
                              code = ProblemCode.InvalidRequest
                              text = text }
                    )
                | None -> Error text)
