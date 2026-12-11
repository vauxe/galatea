namespace Galatea.Agent

open System
open System.IO
open System.Text.Json

/// SQLite v2 uses external union tags with positional fields. Fieldless cases and single-case
/// string IDs are bare strings. Record field order is part of the frozen byte representation.
module internal StoreJson =
    open JsonOutput

    let private tagged name values = fields [ name, array values ]

    let private invalid expected =
        raise (JsonException("Invalid stored " + expected + "."))

    let private read decode (json: string) =
        use doc = JsonDocument.Parse json

        try
            decode doc.RootElement
        with
        | :? InvalidOperationException as e -> raise (JsonException("Invalid stored JSON value.", e))
        | :? FormatException as e -> raise (JsonException("Invalid stored number.", e))

    let private stringValue (e: JsonElement) =
        match e.GetString() with
        | null -> invalid "string"
        | value -> value

    let private required name =
        function
        | ValueSome value -> value
        | ValueNone -> raise (JsonException("Missing stored field: " + name))

    let private list decode (e: JsonElement) =
        e.EnumerateArray() |> Seq.map decode |> List.ofSeq

    let private option decode (e: JsonElement) =
        if e.ValueKind = JsonValueKind.Null then
            None
        else
            Some(decode e)

    let private (|Fieldless|OneField|TwoFields|) (e: JsonElement) =
        match e.ValueKind with
        | JsonValueKind.String -> Fieldless(stringValue e)
        | JsonValueKind.Object ->
            let mutable properties = e.EnumerateObject()

            if not (properties.MoveNext()) then
                invalid "union tag"

            let tag = properties.Current

            if properties.MoveNext() then
                invalid "union tag"

            match tag.Value.GetArrayLength() with
            | 0 -> Fieldless tag.Name
            | 1 -> OneField(tag.Name, tag.Value[0])
            | 2 -> TwoFields(tag.Name, tag.Value[0], tag.Value[1])
            | _ -> invalid "union field count"
        | _ -> invalid "union tag"

    let strings values = items text values |> render
    let readStrings json = read (list stringValue) json

    let workspaceAccessKey =
        function
        | WorkspaceAccess.ReadOnly -> "read_only"
        | WorkspaceAccess.ReadWrite -> "read_write"

    let readWorkspaceAccess =
        function
        | "read_only" -> WorkspaceAccess.ReadOnly
        | "read_write" -> WorkspaceAccess.ReadWrite
        | value -> raise (InvalidDataException $"Invalid workspace access '{value}'.")

    let encodeExtraDirs extraDirs =
        extraDirs
        |> items (fun (directory: ExtraDir) ->
            fields
                [
                    "path", text directory.path
                    "access", text (workspaceAccessKey directory.access)
                ])
        |> render

    let decodeExtraDirs json =
        let extraDir (value: JsonElement) : ExtraDir =
            if
                value.ValueKind <> JsonValueKind.Object
                || Seq.length (value.EnumerateObject()) <> 2
            then
                invalid "extra directory"

            match value.TryGetProperty "path", value.TryGetProperty "access" with
            | (true, path), (true, access) ->
                {
                    path = stringValue path
                    access = readWorkspaceAccess (stringValue access)
                }
            | _ -> invalid "extra directory"

        if json = "[]" then
            []
        else
            read
                (fun value ->
                    if
                        value.ValueKind <> JsonValueKind.Array
                        || value.GetArrayLength() > Galatea.ContentLimits.maxExtraDirs
                    then
                        invalid "extra directories"

                    list extraDir value)
                json

    let private status =
        function
        | TodoStatus.Pending -> text "Pending"
        | TodoStatus.InProgress -> text "InProgress"
        | TodoStatus.Done -> text "Done"
        | TodoStatus.Skipped -> text "Skipped"
        | TodoStatus.Failed -> text "Failed"

    let private readStatus e =
        match stringValue e with
        | "Pending" -> TodoStatus.Pending
        | "InProgress" -> TodoStatus.InProgress
        | "Done" -> TodoStatus.Done
        | "Skipped" -> TodoStatus.Skipped
        | "Failed" -> TodoStatus.Failed
        | _ -> invalid "TodoStatus"

    let private todo (value: TodoItem) =
        fields [ "title", text value.title; "status", status value.status ]

    let private readTodo (e: JsonElement) : TodoItem =
        let mutable title = ValueNone
        let mutable status = ValueNone

        for prop in e.EnumerateObject() do
            match prop.Name with
            | "title" -> title <- ValueSome(stringValue prop.Value)
            | "status" -> status <- ValueSome(readStatus prop.Value)
            | _ -> ()

        {
            title = required "title" title
            status = required "status" status
        }

    let private part =
        function
        | Part.Text value -> tagged "Text" [ text value ]
        | Part.Image(FileRef id, mediaType) -> tagged "Image" [ text id; text mediaType ]
        | Part.Saved(FileRef id, preview) -> tagged "Saved" [ text id; text preview ]
        | Part.Diff(preview, saved) -> tagged "Diff" [ text preview; optional (fun (FileRef path) -> text path) saved ]
        | Part.TodoList todos -> tagged "TodoList" [ items todo todos ]

    let private readPart e =
        match e with
        | OneField("Text", value) -> Part.Text(stringValue value)
        | TwoFields("Image", path, mediaType) -> Part.Image(FileRef(stringValue path), stringValue mediaType)
        | TwoFields("Saved", path, preview) -> Part.Saved(FileRef(stringValue path), stringValue preview)
        | TwoFields("Diff", preview, saved) -> Part.Diff(stringValue preview, option (stringValue >> FileRef) saved)
        | OneField("TodoList", todos) -> Part.TodoList(list readTodo todos)
        | _ -> invalid "Part"

    let readParts json = read (list readPart) json

    let private outcome =
        function
        | Outcome.Returned parts -> tagged "Returned" [ items part parts ]
        | Outcome.Failed reason -> tagged "Failed" [ text reason ]
        | Outcome.Denied reason -> tagged "Denied" [ text reason ]
        | Outcome.Cancelled -> text "Cancelled"
        | Outcome.Unknown reason -> tagged "Unknown" [ text reason ]

    let private readOutcome e =
        match e with
        | OneField("Returned", parts) -> Outcome.Returned(list readPart parts)
        | OneField("Failed", reason) -> Outcome.Failed(stringValue reason)
        | OneField("Denied", reason) -> Outcome.Denied(stringValue reason)
        | Fieldless "Cancelled" -> Outcome.Cancelled
        | OneField("Unknown", reason) -> Outcome.Unknown(stringValue reason)
        | _ -> invalid "Outcome"

    let private activeTaskState =
        function
        | ActiveTaskState.Pending -> text "Pending"
        | ActiveTaskState.Approved -> text "Approved"
        | ActiveTaskState.WaitingForPermission directory -> tagged "WaitingForPermission" [ optional text directory ]
        | ActiveTaskState.WaitingForAnswer -> text "WaitingForAnswer"
        | ActiveTaskState.Running -> text "Running"

    let private taskState =
        function
        | TaskState.Active state -> activeTaskState state
        | TaskState.Done result -> tagged "Done" [ outcome result ]

    let private readActiveTaskState e =
        match e with
        | Fieldless "Pending" -> ActiveTaskState.Pending
        | Fieldless "Approved" -> ActiveTaskState.Approved
        | OneField("WaitingForPermission", directory) ->
            ActiveTaskState.WaitingForPermission(option stringValue directory)
        | Fieldless "WaitingForAnswer" -> ActiveTaskState.WaitingForAnswer
        | Fieldless "Running" -> ActiveTaskState.Running
        | _ -> invalid "ActiveTaskState"

    let private readTaskState e =
        match e with
        | OneField("Done", result) -> TaskState.Done(readOutcome result)
        | _ -> TaskState.Active(readActiveTaskState e)

    let private peer =
        function
        | PeerOrigin.Session(SessionId id) -> tagged "Session" [ text id ]
        | PeerOrigin.Group(GroupId id) -> tagged "Group" [ text id ]

    let private readPeer e =
        match e with
        | OneField("Session", id) -> PeerOrigin.Session(SessionId(stringValue id))
        | OneField("Group", id) -> PeerOrigin.Group(GroupId(stringValue id))
        | _ -> invalid "PeerOrigin"

    let private source =
        function
        | Source.User -> text "User"
        | Source.Peer origin -> tagged "Peer" [ peer origin ]
        | Source.Task(TaskId id) -> tagged "Task" [ text id ]
        | Source.System name -> tagged "System" [ text name ]

    let private readSource e =
        match e with
        | Fieldless "User" -> Source.User
        | OneField("Peer", origin) -> Source.Peer(readPeer origin)
        | OneField("Task", id) -> Source.Task(TaskId(stringValue id))
        | OneField("System", name) -> Source.System(stringValue name)
        | _ -> invalid "Source"

    let private reply =
        function
        | TaskReply.Finished result -> tagged "Finished" [ outcome result ]
        | TaskReply.Started(TaskId task, FileRef path) -> tagged "Started" [ text task; text path ]

    let private readReply e =
        match e with
        | OneField("Finished", result) -> TaskReply.Finished(readOutcome result)
        | TwoFields("Started", task, path) -> TaskReply.Started(TaskId(stringValue task), FileRef(stringValue path))
        | _ -> invalid "TaskReply"

    let private stop =
        function
        | StopReason.Natural -> text "Natural"
        | StopReason.ToolUse -> text "ToolUse"
        | StopReason.OutputLimit -> text "OutputLimit"
        | StopReason.ContextLimit -> text "ContextLimit"
        | StopReason.Other reason -> tagged "Other" [ text reason ]

    let private readStop e =
        match e with
        | Fieldless "Natural" -> StopReason.Natural
        | Fieldless "ToolUse" -> StopReason.ToolUse
        | Fieldless "OutputLimit" -> StopReason.OutputLimit
        | Fieldless "ContextLimit" -> StopReason.ContextLimit
        | OneField("Other", reason) -> StopReason.Other(stringValue reason)
        | _ -> invalid "StopReason"

    let private usage (value: Usage) =
        fields
            [
                "input", number value.input
                "output", number value.output
                "cacheRead", number value.cacheRead
                "cacheWrite", number value.cacheWrite
            ]

    let private readUsage (e: JsonElement) : Usage =
        let mutable input = ValueNone
        let mutable output = ValueNone
        let mutable cacheRead = ValueNone
        let mutable cacheWrite = ValueNone

        for prop in e.EnumerateObject() do
            match prop.Name with
            | "input" -> input <- ValueSome(prop.Value.GetInt64())
            | "output" -> output <- ValueSome(prop.Value.GetInt64())
            | "cacheRead" -> cacheRead <- ValueSome(prop.Value.GetInt64())
            | "cacheWrite" -> cacheWrite <- ValueSome(prop.Value.GetInt64())
            | _ -> ()

        {
            input = required "input" input
            output = required "output" output
            cacheRead = required "cacheRead" cacheRead
            cacheWrite = required "cacheWrite" cacheWrite
        }

    let private call (value: ToolCall) =
        fields
            [
                "id", text value.id
                "name", text value.name
                "arguments", text value.arguments
            ]

    let private readCall (e: JsonElement) : ToolCall =
        let mutable id = ValueNone
        let mutable name = ValueNone
        let mutable arguments = ValueNone

        for prop in e.EnumerateObject() do
            match prop.Name with
            | "id" -> id <- ValueSome(stringValue prop.Value)
            | "name" -> name <- ValueSome(stringValue prop.Value)
            | "arguments" -> arguments <- ValueSome(stringValue prop.Value)
            | _ -> ()

        {
            id = required "id" id
            name = required "name" name
            arguments = required "arguments" arguments
        }

    let private assistant (value: AssistantTurn) =
        fields
            [
                "model", text value.model
                "parts", items part value.parts
                "calls", items call value.calls
                "reasoning", optional text value.reasoning
                "native", optional text value.native
                "usage", usage value.usage
                "stop", stop value.stop
            ]

    let private readAssistant (e: JsonElement) : AssistantTurn =
        let mutable model = ValueNone
        let mutable parts = ValueNone
        let mutable calls = ValueNone
        let mutable reasoning = ValueNone
        let mutable native = ValueNone
        let mutable usage = ValueNone
        let mutable stop = ValueNone

        for prop in e.EnumerateObject() do
            match prop.Name with
            | "model" -> model <- ValueSome(stringValue prop.Value)
            | "parts" -> parts <- ValueSome(list readPart prop.Value)
            | "calls" -> calls <- ValueSome(list readCall prop.Value)
            | "reasoning" -> reasoning <- ValueSome(option stringValue prop.Value)
            | "native" -> native <- ValueSome(option stringValue prop.Value)
            | "usage" -> usage <- ValueSome(readUsage prop.Value)
            | "stop" -> stop <- ValueSome(readStop prop.Value)
            | _ -> ()

        {
            model = required "model" model
            parts = required "parts" parts
            calls = required "calls" calls
            reasoning = required "reasoning" reasoning
            native = required "native" native
            usage = required "usage" usage
            stop = required "stop" stop
        }

    let private body =
        function
        | MessageBody.Input(origin, parts) -> tagged "Input" [ source origin; items part parts ]
        | MessageBody.Assistant turn -> tagged "Assistant" [ assistant turn ]
        | MessageBody.Result(callId, result) -> tagged "Result" [ text callId; reply result ]
        | MessageBody.Summary value -> tagged "Summary" [ text value ]
        | MessageBody.Notice value -> tagged "Notice" [ text value ]

    let private readBody e =
        match e with
        | TwoFields("Input", origin, parts) -> MessageBody.Input(readSource origin, list readPart parts)
        | OneField("Assistant", turn) -> MessageBody.Assistant(readAssistant turn)
        | TwoFields("Result", callId, reply) -> MessageBody.Result(stringValue callId, readReply reply)
        | OneField("Summary", value) -> MessageBody.Summary(stringValue value)
        | OneField("Notice", value) -> MessageBody.Notice(stringValue value)
        | _ -> invalid "MessageBody"

    let private mode =
        function
        | PermissionMode.Plan -> text "Plan"
        | PermissionMode.Auto -> text "Auto"
        | PermissionMode.Ask -> text "Ask"
        | PermissionMode.Bypass -> text "Bypass"

    let private readMode e =
        match stringValue e with
        | "Plan" -> PermissionMode.Plan
        | "Auto" -> PermissionMode.Auto
        | "Ask" -> PermissionMode.Ask
        | "Bypass" -> PermissionMode.Bypass
        | _ -> invalid "PermissionMode"

    let private settings (value: Settings) =
        fields
            [
                "providerProfile", optional text value.providerProfile
                "instructions", optional text value.instructions
                "model", text value.model
                "effort", optional text value.effort
                "profile", optional text value.profile
                "rawPrompt", boolean value.rawPrompt
                "tools", items text value.tools
                "mode", mode value.mode
            ]

    let private readSettings workspace extraDirs (e: JsonElement) : Settings =
        let mutable providerProfile = ValueNone
        let mutable instructions = ValueNone
        let mutable model = ValueNone
        let mutable effort = ValueNone
        let mutable profile = ValueNone
        let mutable rawPrompt = ValueNone
        let mutable tools = ValueNone
        let mutable mode = ValueNone

        for prop in e.EnumerateObject() do
            match prop.Name with
            | "providerProfile" -> providerProfile <- ValueSome(option stringValue prop.Value)
            | "instructions" -> instructions <- ValueSome(option stringValue prop.Value)
            | "model" -> model <- ValueSome(stringValue prop.Value)
            | "effort" -> effort <- ValueSome(option stringValue prop.Value)
            | "profile" -> profile <- ValueSome(option stringValue prop.Value)
            | "rawPrompt" -> rawPrompt <- ValueSome(prop.Value.GetBoolean())
            | "tools" -> tools <- ValueSome(list stringValue prop.Value |> Set.ofList)
            | "mode" -> mode <- ValueSome(readMode prop.Value)
            | _ -> ()

        {
            providerProfile = required "providerProfile" providerProfile
            instructions = required "instructions" instructions
            model = required "model" model
            effort = required "effort" effort
            workspace = workspace
            extraDirs = extraDirs
            profile = required "profile" profile
            rawPrompt = required "rawPrompt" rawPrompt
            tools = required "tools" tools
            mode = required "mode" mode
        }

    let groupPost (GroupId id) sender content dispatch =
        let recipients =
            match dispatch with
            | GroupDispatch.NoteOnly -> text "NoteOnly"
            | GroupDispatch.Coordinator -> text "Coordinator"
            | GroupDispatch.All -> text "All"
            | GroupDispatch.Handles names -> tagged "Handles" [ items text names ]

        array
            [
                text id
                optional (fun (SessionId sid) -> text sid) sender
                text content
                recipients
            ]
        |> render


    let encodeBody value = render (body value)
    let decodeBody json = read readBody json
    let encodeSettings value = render (settings value)

    let decodeSettings workspace extraDirs json =
        read (readSettings workspace extraDirs) json

    let encodeUsage value = render (usage value)
    let decodeUsage json = read readUsage json
    let encodeTaskState value = render (taskState value)
    let decodeTaskState json = read readTaskState json
    let decodeActiveTaskState json = read readActiveTaskState json

module internal TaskFactsJson =
    let write (TaskFacts.Shell(exitCode, timedOut)) =
        JsonOutput.fields
            [
                "exitCode", JsonOutput.optional (int64 >> JsonOutput.number) exitCode
                "kind", JsonOutput.text "shell"
                "timedOut", JsonOutput.boolean timedOut
            ]
        |> JsonOutput.render

    let read (text: string) =
        use doc = JsonDocument.Parse text
        let value = doc.RootElement

        let invalid () =
            raise (JsonException "Invalid stored shell task facts.")

        if
            value.ValueKind <> JsonValueKind.Object
            || Seq.length (value.EnumerateObject()) <> 3
        then
            invalid ()

        match value.TryGetProperty "kind", value.TryGetProperty "exitCode", value.TryGetProperty "timedOut" with
        | (true, kind), (true, code), (true, timedOut) when
            kind.ValueKind = JsonValueKind.String
            && kind.ValueEquals "shell"
            && (timedOut.ValueKind = JsonValueKind.True
                || timedOut.ValueKind = JsonValueKind.False)
            ->
            let exitCode =
                match code.ValueKind with
                | JsonValueKind.Null -> None
                | JsonValueKind.Number ->
                    match code.TryGetInt32() with
                    | true, n -> Some n
                    | _ -> invalid ()
                | _ -> invalid ()

            TaskFacts.Shell(exitCode, timedOut.GetBoolean())
        | _ -> invalid ()
