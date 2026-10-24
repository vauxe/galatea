module Galatea.App.HistoryResponseFixtures

open System.Text.Json
open Galatea.Protocol

/// Old compact fixture bodies pass through the production response decoder.
let notification (id, data: JsonElement) =
    let view =
        if data.TryGetProperty "entries" |> fst then
            "conversation"
        elif data.TryGetProperty "digest" |> fst then
            "content_bytes"
        elif data.TryGetProperty "field" |> fst then
            "record_text"
        else
            "conversation"

    match HistoryReply.decode view data with
    | Ok reply -> Notification.History(id, reply)
    | Error error ->
        Notification.Problem
            { id = Some id
              session = None
              text = error }
