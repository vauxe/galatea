module Galatea.App.HistoryResponseFixtures

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

/// The host writes `snapshot` and `cursor` on every conversation page; compact fixtures leave them out.
let private withPageMembers (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    for name in [ "snapshot"; "cursor" ] do
        if not (node.ContainsKey name) then
            node[name] <- null

    JsonSerializer.SerializeToElement node

/// Old compact fixture bodies pass through the production response decoder.
let notification (id, data: JsonElement) =
    let view, data =
        if data.TryGetProperty "entries" |> fst then
            "conversation", withPageMembers data
        elif data.TryGetProperty "digest" |> fst then
            "content_bytes", data
        elif data.TryGetProperty "field" |> fst then
            "record_text", data
        else
            "conversation", data

    match HistoryReply.decode view data with
    | Ok reply -> Notification.History(id, reply)
    | Error error ->
        Notification.Problem
            { id = Some id
              session = None
              text = error }
