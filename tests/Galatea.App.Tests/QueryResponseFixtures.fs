module Galatea.App.QueryResponseFixtures

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

let snapshot session : SessionSnapshot =
    { instance = "fixture"
      revision = 0L
      session = session
      selector = session
      title = None
      preview = ""
      parent = None
      state = SessionRunState.Idle
      goal = None
      binding =
        { model = "test"
          reasoning_effort = None
          workdir = TestPaths.absolutePath "/project"
          tools = []
          read_scope = []
          write_scope = [] }
      question = None
      budget_owner = session
      budget_limit = None
      balance = None
      history_position = 0L
      active_calls = []
      tokens_charged = 0L
      blocked_calls = []
      running_calls = 0
      context =
        { estimated_tokens = None
          window_tokens = 1000L } }

let capabilities session : CapabilityPage =
    { session_id = session
      version = "fixture"
      binding = (snapshot session).binding
      entries = []
      cursor = None }

// Compact UI fixtures supply only the fields relevant to their interaction.
// Complete snapshot fixtures retain missing synchronization fields for rejection tests.
let private entryJson (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    if not (node.ContainsKey "instance") then
        let defaults =
            (JsonSerializer.SerializeToNode(snapshot "fixture-session") |> nonNull).AsObject()

        for field in node do
            if field.Key = "binding" && not (isNull field.Value) then
                for binding in (nonNull field.Value).AsObject() do
                    (nonNull defaults["binding"])[binding.Key] <-
                        if isNull binding.Value then
                            null
                        else
                            (nonNull binding.Value).DeepClone()
            else
                defaults[field.Key] <-
                    if isNull field.Value then
                        null
                    else
                        (nonNull field.Value).DeepClone()

        node.Clear()

        for field in defaults do
            node[field.Key] <-
                if isNull field.Value then
                    null
                else
                    (nonNull field.Value).DeepClone()

    if not (node.ContainsKey "priority") then
        node["priority"] <- JsonValue.Create 2L

    if not (node.ContainsKey "last_activity") then
        node["last_activity"] <- JsonValue.Create 0L

    if not (node.ContainsKey "activity") then
        node["activity"] <- JsonValue.Create "Idle"

    JsonSerializer.SerializeToElement node

let entry data =
    let value = entryJson data

    { snapshot = SessionSnapshot.decode value |> Result.defaultWith failwith
      activity = value.GetProperty("activity").GetString() |> nonNull
      priority = value.GetProperty("priority").GetInt64()
      last_activity = value.GetProperty("last_activity").GetInt64() }

let sessionPage (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    if node.ContainsKey "entries" then
        let entries =
            (nonNull node["entries"]).AsArray()
            |> Seq.map (fun item ->
                JsonSerializer.SerializeToElement item
                |> entryJson
                |> fun value -> JsonNode.Parse(value.GetRawText()))
            |> Seq.toArray

        node["entries"] <- JsonArray entries

    if not (node.ContainsKey "cursor") then
        node["cursor"] <- null

    JsonSerializer.SerializeToElement node |> SessionPage.decode

let notification (kind, id, data: JsonElement) =
    let decoded =
        match kind with
        | "sessions" -> sessionPage data |> Result.map (fun page -> Notification.Sessions(id, page))
        | "settings" ->
            if data.TryGetProperty("entries") |> fst then
                CapabilityPage.decode data
                |> Result.map (fun page -> Notification.Capabilities(id, page))
            else
                SettingsSnapshot.decode data
                |> Result.map (fun snapshot -> Notification.Settings(id, snapshot))
        | "renamed" ->
            match data.TryGetProperty "session" with
            | true, value -> Ok(Notification.Renamed(id, value.GetString() |> nonNull))
            | _ -> Error "Rename fixture requires a Session."
        | _ -> failwith ("Unsupported fixture response: " + kind)

    match decoded with
    | Ok response -> response
    | Error error ->
        Notification.Problem
            { id = Some id
              session = None
              text = error }
