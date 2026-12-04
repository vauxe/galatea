module Galatea.App.QueryResponseFixtures

open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol

let snapshot session : SessionSnapshot =
    {
        group_id = None
        instance = "fixture"
        session = session
        selector = session
        title = None
        preview = ""
        parent = None
        state = SessionRunState.Idle
        stepping = false
        binding =
            {
                provider = None
                model = "test"
                reasoning_effort = None
                tools = []
                permission_mode = SessionPermissionMode.Ask
            }
        todos = None
        question = None
        root = session
        profile = None
        workspace = WorkspaceSnapshot.Dir(TestPaths.absolutePath "/project", SnapshotAccess.ReadWrite)
        head = None
        budget_limit = None
        tokens_charged = 0L
        context =
            {
                estimated_tokens = None
                window_tokens = 1000L
            }
    }

let capabilities session : CapabilityPage =
    {
        session_id = Some session
        entries = []
        cursor = None
        inherited_tools = None
    }

let hostStatus: HostStatusSnapshot =
    {
        instance = "test-host"
        pid = 42
        uptime_ms = 2000L
        connected_clients = 1
        db_bytes = 1000L
        wal_bytes = 0L
        sessions_dir_bytes = 0L
        leaf_tasks_running = 0
        leaf_tasks_pending = 0
        leaf_tasks_limit = 4
        sessions = []
    }

let context: ContextBreakdownSnapshot =
    {
        context_window = 1152L
        reserved_output = 152L
        usable_window = 1000L
        estimated_input = 420L
        anchored_to_reported = true
        system_instructions_tokens = 100L
        builtin_tools_tokens = 20L
        mcp_tools_tokens = 60L
        user_tokens = 10L
        assistant_tokens = 30L
        tool_results_tokens = 100L
        summary_and_notices_tokens = 10L
        microcompacted_results = 0
        image_parts = 0
        cache_audit = None
        spent =
            {
                input = 400L
                output = 50L
                cache_read = 100L
                cache_write = 10L
            }
        top_consumers =
            [
                {
                    kind = "mcp"
                    label = "fixture"
                    estimated_tokens = 60L
                }
            ]
    }

// Compact UI fixtures supply only the fields relevant to their interaction.
// Complete snapshot fixtures retain missing synchronization fields for rejection tests.
let private entryJson (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    if node.ContainsKey "snapshot" then
        data
    else
        if not (node.ContainsKey "instance") then
            let defaults =
                (HostJson.serializeToNode (snapshot "fixture-session") |> nonNull).AsObject()

            for field in node do
                if field.Key = "binding" && not (isNull field.Value) then
                    for binding in (nonNull field.Value).AsObject() do
                        (nonNull defaults["binding"])[binding.Key] <- (nonNull binding.Value).DeepClone()
                else
                    defaults[field.Key] <- (nonNull field.Value).DeepClone()

            node.Clear()

            for field in defaults do
                node[field.Key] <- (nonNull field.Value).DeepClone()

        let entry = JsonObject()

        let extract name (fallback: JsonNode | null) =
            entry[name] <-
                if node.ContainsKey name then
                    (nonNull node[name]).DeepClone()
                else
                    nonNull fallback

            node.Remove name |> ignore

        extract "priority" (JsonValue.Create 2L)
        extract "last_activity" (JsonValue.Create 0L)
        extract "activity" (JsonValue.Create "Idle")

        entry["snapshot"] <- node
        JsonSerializer.SerializeToElement entry

let entry data =
    let value = entryJson data

    let page = HostJson.serializeToElement {| entries = [ value ] |}

    match HostJson.decode<SessionPage> page with
    | Ok page -> List.exactlyOne page.entries
    | Error error -> failwith error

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

    JsonSerializer.SerializeToElement node |> HostJson.decode<SessionPage>

let notification (kind, id, data: JsonElement) =
    let decoded =
        match kind with
        | "sessions" -> sessionPage data |> Result.map (fun page -> Notification.Sessions(id, page))
        | "settings" ->
            if data.TryGetProperty("entries") |> fst then
                HostJson.decode<CapabilityPage> data
                |> Result.map (fun page -> Notification.Capabilities(id, page))
            else
                HostJson.decode<SettingsSnapshot> data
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
            {
                id = Some id
                session = None
                code = ProblemCode.Refused
                text = error
            }
