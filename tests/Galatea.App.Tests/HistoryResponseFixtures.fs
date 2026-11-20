module Galatea.App.HistoryResponseFixtures

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

/// A complete wire item whose optional members are absent; `extra` adds members such as `,"record":"r"`.
let itemText (id: string) (extra: string) =
    "{\"id\":\""
    + id
    + "\",\"session\":\"s\",\"sequence\":0,\"recorded_at_ms\":0,\"kind\":\"assistant\",\"label\":\"\",\"parts\":[],\"part_count\":0,\"availability\":\"exact\""
    + extra
    + "}"

/// The host writes `session`, `sequence`, `recorded_at_ms`, `kind`, `label`, `parts`, `part_count`, and
/// `availability` on every item; compact fixtures leave them out.
let private withItemMembers (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    for item in (nonNull node["entries"]).AsArray() do
        let item = (nonNull item).AsObject()

        let count =
            match item["parts"] with
            | :? JsonArray as parts -> parts.Count
            | _ -> 0

        let defaults =
            (JsonNode.Parse(
                "{\"session\":\"\",\"sequence\":0,\"recorded_at_ms\":0,\"kind\":\"assistant\",\"label\":\"\",\"parts\":[],\"part_count\":"
                + string count
                + ",\"availability\":\"exact\"}"
             )
             |> nonNull)
                .AsObject()

        for field in defaults do
            if not (item.ContainsKey field.Key) then
                item[field.Key] <- (nonNull field.Value).DeepClone()

    JsonSerializer.SerializeToElement node

/// Old compact fixture bodies pass through the production response decoder.
let notification (id, data: JsonElement) =
    let view, data =
        if data.TryGetProperty "entries" |> fst then
            "conversation", withItemMembers data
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
              code = ProblemCode.Refused
              text = error }
