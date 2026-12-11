module Galatea.App.QueryResponseFixtures

open Galatea.Core
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.Tui

let cached (details: (string * SessionDetail) list) =
    {
        detailedIds = details |> Seq.map fst |> Set.ofSeq
        entries =
            details
            |> List.map (fun (id, detail) ->
                id,
                { SessionEntry.Empty with
                    parent = detail.parent
                    observation = SessionObservation.Cached(Some detail)
                })
            |> Map.ofList
    }

let listed (rows: SessionListEntry list) =
    List.fold (fun (index: SessionIndex) row -> index.list row) SessionIndex.Empty rows

let panelRows (state: ClientSnapshot) =
    state.panel
    |> Option.bind _.sessions
    |> Option.map (HubModel.rows state.sessions)
    |> Option.defaultValue []
    |> List.map (fun row -> row.snapshot.session, row)
    |> Map.ofList


let snapshot session : SessionDetail =
    {
        group_id = None
        revision = 0L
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
                permission_mode = PermissionMode.Default
                escalation = EscalationPolicy.Ask
            }
        todos = None
        question = None
        root = session
        profile = None
        workspace = WorkspaceSnapshot.Dir(TestPaths.absolutePath "/project", WorkspaceAccess.ReadWrite)
        extra_dirs = []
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
    CapabilityPage.Session(session, [], None)

let hostStatus: HostStatusSnapshot =
    {
        instance = "test-host"
        pid = 42
        uptime_ms = 2000L
        connected_clients = 1
        db_bytes = 1000L
        wal_bytes = 0L
        sessions_dir_bytes = Some 0L
        leaf_tasks_running = 0
        leaf_tasks_pending = 0
        leaf_tasks_limit = 4
        cursor = None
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
                    label = "fixture"
                    estimated_tokens = 60L
                }
            ]
    }

// Compact UI fixtures supply only the fields relevant to their interaction.
// Complete snapshot fixtures retain missing synchronization fields for rejection tests.
let private entryJson (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    if node.ContainsKey "summary" then
        data
    else
        let source =
            match node["snapshot"] with
            | :? JsonObject as detail -> detail
            | _ -> node

        let fallback =
            snapshot "fixture-session"
            |> SessionSummary.ofDetail
            |> TestJson.node
            |> nonNull

        let summary = JsonObject()

        for name in
            [
                "session"
                "group_id"
                "selector"
                "title"
                "preview"
                "parent"
                "state"
                "workspace"
            ] do
            if source.ContainsKey name then
                if not (isNull source[name]) then
                    summary[name] <- (nonNull source[name]).DeepClone()
            elif not (source.ContainsKey "instance") && not (isNull fallback[name]) then
                summary[name] <- (nonNull fallback[name]).DeepClone()

        let entry = JsonObject()
        entry["summary"] <- summary

        for name, defaultValue in
            [
                "priority", TestJson.node 2
                "last_activity", TestJson.node 0
                "activity", TestJson.node "Idle"
            ] do
            entry[name] <-
                if node.ContainsKey name then
                    (nonNull node[name]).DeepClone()
                else
                    nonNull defaultValue

        TestJson.element entry

let entry data =
    let value = entryJson data

    let page = TestJson.element (TestJson.objectValue [ "entries", box ([ value ]) ])

    match (TestJson.decode ProtocolCodecs.sessionPage) page with
    | Ok page -> List.exactlyOne page.entries
    | Error error -> failwith error

let sessionPage (data: JsonElement) =
    let node = (JsonNode.Parse(data.GetRawText()) |> nonNull).AsObject()

    if node.ContainsKey "entries" then
        let entries =
            (nonNull node["entries"]).AsArray()
            |> Seq.map (fun item ->
                TestJson.element item
                |> entryJson
                |> fun value -> JsonNode.Parse(value.GetRawText()))
            |> Seq.toArray

        node["entries"] <- JsonArray entries

    TestJson.element node |> (TestJson.decode ProtocolCodecs.sessionPage)

let notification (kind, id, data: JsonElement) =
    let decoded =
        match kind with
        | "sessions" ->
            sessionPage data
            |> Result.map (fun page -> ServerFrame.Reply(id, HostReply.Sessions(page)))
        | "settings" ->
            if data.TryGetProperty("entries") |> fst then
                (TestJson.decode ProtocolCodecs.capabilityPage) data
                |> Result.map (fun page -> ServerFrame.Reply(id, HostReply.Capabilities(page)))
            else
                (TestJson.decode ProtocolCodecs.settingsSnapshot) data
                |> Result.map (fun snapshot -> ServerFrame.Reply(id, HostReply.Settings(snapshot)))
        | "renamed" ->
            match data.TryGetProperty "session" with
            | true, value -> Ok(ServerFrame.Reply(id, HostReply.Renamed(value.GetString() |> nonNull)))
            | _ -> Error "Rename fixture requires a Session."
        | _ -> failwith ("Unsupported fixture response: " + kind)

    match decoded with
    | Ok response -> response
    | Error error ->
        ServerFrame.Problem
            {
                owner = ProblemOwner.Request id
                code = ProblemCode.Refused
                text = error
            }

let configured settings (state: ClientSnapshot) =
    { ClientState.invalidateModelCapabilities settings state with
        conversationDefaults = Some settings
    }

let provider state =
    let provider, _, _ =
        ClientState.conversationBinding state (ClientState.conversation state)

    provider

let model state =
    let _, model, _ =
        ClientState.conversationBinding state (ClientState.conversation state)

    model

let effort state =
    let _, _, effort =
        ClientState.conversationBinding state (ClientState.conversation state)

    effort

let withPmx options (state: ClientSnapshot) =
    { state with
        preferences =
            { state.preferences with
                avatar = Some options
            }
        interaction =
            { state.interaction with
                avatar = Some AvatarInteraction.initial
            }
    }

let withCompanion options (state: ClientSnapshot) =
    { state with
        preferences =
            { state.preferences with
                avatar = None
                companion = options
            }
        interaction =
            { state.interaction with
                avatar = Some AvatarInteraction.initial
            }
    }
