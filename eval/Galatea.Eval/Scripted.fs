namespace Galatea.Eval

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Microsoft.Data.Sqlite
open Microsoft.VisualBasic.FileIO

module Scripted =
    let private json value = JsonSerializer.Serialize value
    let private element value = JsonSerializer.SerializeToElement value
    let private prop (value: JsonElement) name = value.GetProperty(name: string)

    let private str (value: JsonElement) =
        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Expected JSON text")

    let private field value name = prop value name |> str
    let private items (value: JsonElement) = value.EnumerateArray() |> Seq.toList

    let private required condition message =
        if not condition then
            failwith message

    let private optional (value: JsonElement) name =
        match value.TryGetProperty(name: string) with
        | true, property -> Some property
        | _ -> None

    let private objectWith (source: string) fieldName =
        let mutable found = None
        let mutable offset = 0

        while found.IsNone && offset < source.Length do
            if source[offset] = '{' then
                try
                    let bytes = Encoding.UTF8.GetBytes(source.Substring(offset))
                    let mutable reader = Utf8JsonReader(ReadOnlySpan<byte>(bytes))
                    use document = JsonDocument.ParseValue(&reader)
                    let value = document.RootElement

                    if value.ValueKind = JsonValueKind.Object && (optional value fieldName).IsSome then
                        found <- Some(value.Clone())
                with :? JsonException ->
                    ()

            offset <- offset + 1

        found
        |> Option.defaultWith (fun () ->
            failwithf "Tool result has no %s: %s" fieldName (source.Substring(0, min 512 source.Length)))

    let private resultFor (request: JsonElement) identity =
        let input = prop request "input" |> items

        let output =
            input
            |> List.rev
            |> List.tryPick (fun item ->
                if
                    (optional item "type"
                     |> Option.exists (fun value -> str value = "function_call_output"))
                    && field item "call_id" = identity
                then
                    Some(field item "output")
                else
                    None)

        match output with
        | Some value when value.StartsWith("Pending Call ", StringComparison.Ordinal) ->
            let actual = value.Substring("Pending Call ".Length).Split('.')[0]

            input
            |> List.rev
            |> List.tryPick (fun item ->
                match optional item "role", optional item "content" with
                | Some role, Some content when str role = "user" && content.ValueKind = JsonValueKind.String ->
                    let text = str content

                    if text.StartsWith("Source: ", StringComparison.Ordinal) then
                        let newline = text.IndexOf('\n')

                        if newline >= 0 then
                            try
                                use header = JsonDocument.Parse(text.Substring(8, newline - 8))
                                let origin = field header.RootElement "origin"

                                if
                                    origin.StartsWith("Call", StringComparison.Ordinal)
                                    && origin.Contains(actual, StringComparison.Ordinal)
                                then
                                    Some(text.Substring(newline + 1))
                                else
                                    None
                            with :? JsonException ->
                                None
                        else
                            None
                    else
                        None
                | _ -> None)
        | value -> value

    let private toolOutput request identity =
        resultFor request identity
        |> Option.map (fun value -> objectWith value "status")

    let private call identity name arguments =
        element
            {| ``type`` = "function_call"
               call_id = identity
               name = name
               arguments = json arguments |}

    let private final text =
        [ element
              {| ``type`` = "message"
                 role = "assistant"
                 content =
                  [| {| ``type`` = "output_text"
                        text = text |} |] |} ]

    let private waiting () =
        final "Waiting for the already submitted file reads."

    type private Fixture(taskId: string) =
        let inputs =
            match taskId with
            | "repository-fix" -> [ "Pricing.fsx" ]
            | "csv-to-json" -> [ "people.csv" ]
            | "independent-totals" -> [ "east.json"; "west.json" ]
            | "interrupted-summary" -> [ "numbers.json" ]
            | "delegated-totals" -> []
            | other -> failwithf "Unknown scripted task %s" other

        let gate = obj ()
        let roles = Dictionary<string, string>()
        let phases = Dictionary<string, int>()
        let children = HashSet<string>()
        let mutable requests = 0
        let mutable step = 0
        let mutable reads: JsonElement list = []
        let mutable artifact = ""
        let mutable expected = ""
        let mutable combined = Unchecked.defaultof<JsonElement>
        let mutable failure: string option = None

        member _.Gate = gate
        member _.Step = step
        member _.Failure = failure
        member _.MarkFailure message = failure <- Some message

        member _.Finished =
            if taskId = "delegated-totals" then
                phases.Count > 0
                && (phases
                    |> Seq.forall (fun entry -> entry.Value = (if roles[entry.Key] = "parent" then 7 else 4)))
                && children.SetEquals [ "east"; "west" ]
            else
                step = 5

        member _.State =
            let phaseText =
                phases
                |> Seq.map (fun entry -> entry.Key + ":" + string entry.Value)
                |> String.concat ","

            sprintf "step=%d, phases={%s}, children={%s}, error=%A" step phaseText (String.concat "," children) failure

        member private _.Advance output =
            step <- step + 1
            output

        member private _.RoleFor(request: JsonElement) =
            let session = field request "prompt_cache_key"

            if not (roles.ContainsKey session) then
                let transcript = prop request "input" |> fun value -> value.GetRawText()

                let role =
                    if transcript.Contains("SCRIPTED_CHILD_EAST", StringComparison.Ordinal) then
                        "east"
                    elif transcript.Contains("SCRIPTED_CHILD_WEST", StringComparison.Ordinal) then
                        "west"
                    else
                        "parent"

                roles.Add(session, role)
                phases.Add(session, 0)

                if role <> "parent" then
                    children.Add role |> ignore

            session, roles[session]

        member private _.ChildReports(request: JsonElement) =
            prop request "input"
            |> items
            |> List.choose (fun item ->
                match optional item "role", optional item "content" with
                | Some role, Some content when str role = "user" && content.ValueKind = JsonValueKind.String ->
                    try
                        let report = objectWith (str content) "handle"

                        if field report "status" = "returned" && (optional report "child").IsSome then
                            Some(field report "handle")
                        else
                            None
                    with _ ->
                        None
                | _ -> None)
            |> Set.ofList

        member private this.Collaborate(request: JsonElement) =
            let session, role = this.RoleFor request
            let phase = phases[session]

            let advance output =
                phases[session] <- phase + 1
                output

            if role = "east" || role = "west" then
                match phase with
                | 0 ->
                    let tools =
                        prop request "tools"
                        |> items
                        |> List.map (fun item -> field item "name")
                        |> Set.ofList

                    required (Set.isSubset (set [ "open"; "apply_patch" ]) tools) "Child tools were not selected"
                    advance [ call "read" "open" {| path = role + ".json" |} ]
                | 1 ->
                    match resultFor request "read" with
                    | None -> waiting ()
                    | Some result ->
                        let values = objectWith result "digest" |> fun value -> field value "text"
                        use parsed = JsonDocument.Parse values
                        let sum = parsed.RootElement |> items |> List.sumBy _.GetInt32()
                        let text = json {| source = role; sum = sum |}
                        phases[session] <- 2

                        [ call
                              "write"
                              "apply_patch"
                              {| changes =
                                  [| {| kind = "create"
                                        path = role + ".total.json"
                                        content = text |} |] |} ]
                | 2 ->
                    if (resultFor request "write").IsNone then
                        waiting ()
                    else
                        advance [ call "verify" "open" {| path = role + ".total.json" |} ]
                | 3 ->
                    match resultFor request "verify" with
                    | None -> waiting ()
                    | Some result ->
                        use parsed =
                            JsonDocument.Parse(objectWith result "digest" |> fun value -> field value "text")

                        let value = parsed.RootElement

                        required
                            (field value "source" = role
                             && (prop value "sum").ValueKind = JsonValueKind.Number)
                            "Child artifact differs from expected result"

                        advance (final (role + " artifact written and reread."))
                | _ -> failwithf "Unexpected %s request phase %d" role phase
            else
                match phase with
                | 0 ->
                    advance
                        [ call "delegate_catalog" "tools" {| query = "delegate" |}
                          call "patch_catalog" "tools" {| query = "apply_patch" |} ]
                | 1 ->
                    let catalogs = [ "delegate_catalog", "delegate"; "patch_catalog", "apply_patch" ]

                    if
                        catalogs
                        |> List.exists (fun (identity, _) -> (resultFor request identity).IsNone)
                    then
                        waiting ()
                    else
                        let keys =
                            catalogs
                            |> List.map (fun (identity, name) ->
                                let result = resultFor request identity |> Option.get

                                objectWith result "tools"
                                |> fun value -> prop value "tools" |> items
                                |> List.find (fun tool -> field tool "name" = name)
                                |> fun tool -> field tool "contract_key")

                        advance [ call "select" "tools" {| select = keys |} ]
                | 2 ->
                    let tools =
                        prop request "tools"
                        |> items
                        |> List.map (fun item -> field item "name")
                        |> Set.ofList

                    required (Set.isSubset (set [ "delegate"; "apply_patch" ]) tools) "Parent tools were not selected"

                    advance
                        [ for side in [ "east"; "west" ] ->
                              call
                                  ("delegate_" + side)
                                  "delegate"
                                  {| operation = "start"
                                     objective =
                                      sprintf
                                          "SCRIPTED_CHILD_%s: read %s.json and write %s.total.json with its integer sum"
                                          (side.ToUpperInvariant())
                                          side
                                          side
                                     tools = [| "open"; "apply_patch"; "tools" |] |} ]
                | 3 ->
                    let starts =
                        [ "east"; "west" ]
                        |> List.map (fun side -> toolOutput request ("delegate_" + side))

                    if starts |> List.exists Option.isNone then
                        waiting ()
                    else
                        let handles =
                            starts
                            |> List.choose id
                            |> List.map (fun value -> field value "handle")
                            |> Set.ofList

                        if not (Set.isSubset handles (this.ChildReports request)) then
                            waiting ()
                        else
                            advance
                                [ for side in [ "east"; "west" ] ->
                                      call ("read_" + side) "open" {| path = side + ".total.json" |} ]
                | 4 ->
                    let reads =
                        [ "east"; "west" ] |> List.map (fun side -> resultFor request ("read_" + side))

                    if reads |> List.exists Option.isNone then
                        waiting ()
                    else
                        let artifacts =
                            reads
                            |> List.choose id
                            |> List.map (fun result ->
                                use parsed =
                                    JsonDocument.Parse(objectWith result "digest" |> fun value -> field value "text")

                                parsed.RootElement.Clone())

                        required
                            (List.map (fun value -> field value "source") artifacts = [ "east"; "west" ])
                            "Child sources differ from expected result"

                        let east, west =
                            (prop artifacts[0] "sum").GetInt32(), (prop artifacts[1] "sum").GetInt32()

                        combined <-
                            element
                                {| east = east
                                   west = west
                                   total = east + west |}

                        advance
                            [ call
                                  "write"
                                  "apply_patch"
                                  {| changes =
                                      [| {| kind = "create"
                                            path = "combined.json"
                                            content = combined.GetRawText() |} |] |} ]
                | 5 ->
                    if (resultFor request "write").IsNone then
                        waiting ()
                    else
                        advance [ call "verify" "open" {| path = "combined.json" |} ]
                | 6 ->
                    match resultFor request "verify" with
                    | None -> waiting ()
                    | Some result ->
                        use actual =
                            JsonDocument.Parse(objectWith result "digest" |> fun value -> field value "text")

                        required
                            (JsonElement.DeepEquals(actual.RootElement, combined))
                            "Combined artifact differs from expected result"

                        advance (
                            final
                                "Both child artifacts were read and integrated; the independent grader checks the result."
                        )
                | _ -> failwithf "Unexpected parent request phase %d" phase

        member private this.RespondOrdinary(request: JsonElement) =
            match step with
            | 0 ->
                this.Advance(
                    call "catalog" "tools" {| query = "apply_patch" |}
                    :: [ for index, path in List.indexed inputs ->
                             call (sprintf "read_%d" index) "open" {| path = path |} ]
                )
            | 1 ->
                let catalog = resultFor request "catalog"

                let results =
                    [ for index in 0 .. inputs.Length - 1 -> resultFor request (sprintf "read_%d" index) ]

                if catalog.IsNone || (results |> List.exists Option.isNone) then
                    waiting ()
                else
                    let keys =
                        objectWith catalog.Value "tools" |> fun value -> prop value "tools" |> items

                    let key =
                        keys
                        |> List.find (fun tool -> field tool "name" = "apply_patch")
                        |> fun tool -> field tool "contract_key"

                    reads <- results |> List.choose id |> List.map (fun result -> objectWith result "digest")
                    this.Advance [ call "select" "tools" {| select = [ key ] |} ]
            | 2 ->
                required
                    (prop request "tools"
                     |> items
                     |> List.exists (fun tool -> field tool "name" = "apply_patch"))
                    "apply_patch was not selected"

                let readText index = field reads[index] "text"

                let values (text: string) =
                    use parsed = JsonDocument.Parse text
                    parsed.RootElement |> items |> List.map _.GetInt32()

                let change =
                    match taskId with
                    | "repository-fix" ->
                        artifact <- "Pricing.fsx"
                        expected <- "let total (prices: float list) = List.sum prices\n"

                        element
                            {| kind = "update"
                               path = artifact
                               expected_digest = field reads[0] "digest"
                               old_text = readText 0
                               new_text = expected |}
                    | "csv-to-json" ->
                        use source = new StringReader(readText 0)
                        use parser = new TextFieldParser(source)
                        parser.SetDelimiters(",")
                        parser.HasFieldsEnclosedInQuotes <- true
                        parser.TrimWhiteSpace <- false

                        let headers =
                            parser.ReadFields()
                            |> Option.ofObj
                            |> Option.defaultWith (fun () -> failwith "CSV header is missing")

                        let nameIndex = Array.findIndex ((=) "name") headers
                        let ageIndex = Array.findIndex ((=) "age") headers
                        let rows = ResizeArray<_>()

                        while not parser.EndOfData do
                            let cells =
                                parser.ReadFields()
                                |> Option.ofObj
                                |> Option.defaultWith (fun () -> failwith "CSV row is missing")

                            rows.Add
                                {| name = cells[nameIndex]
                                   age = Int32.Parse cells[ageIndex] |}

                        artifact <- "people.json"
                        expected <- json (rows.ToArray())

                        element
                            {| kind = "create"
                               path = artifact
                               content = expected |}
                    | "interrupted-summary" ->
                        let numbers = values (readText 0)
                        artifact <- "summary.json"

                        expected <-
                            json
                                {| count = numbers.Length
                                   sum = List.sum numbers
                                   maximum = List.max numbers |}

                        element
                            {| kind = "create"
                               path = artifact
                               content = expected |}
                    | _ ->
                        let east, west = List.sum (values (readText 0)), List.sum (values (readText 1))
                        artifact <- "totals.json"

                        expected <-
                            json
                                {| east = east
                                   west = west
                                   combined = east + west |}

                        element
                            {| kind = "create"
                               path = artifact
                               content = expected |}

                this.Advance [ call "write" "apply_patch" {| changes = [ change ] |} ]
            | 3 -> this.Advance [ call "verify" "open" {| path = artifact |} ]
            | 4 ->
                match resultFor request "verify" with
                | None -> waiting ()
                | Some result ->
                    let actual = objectWith result "digest" |> fun value -> field value "text"
                    required (actual = expected) "Tool read does not match the expected artifact"

                    this.Advance(
                        final "Scripted artifact written and reread; the independent grader checks its behavior."
                    )
            | _ -> failwith "Unexpected extra model request"

        member this.Respond(request: JsonElement) =
            requests <- requests + 1
            required (requests <= 80) "Unexpected request loop"

            if taskId = "delegated-totals" then
                this.Collaborate request
            else
                this.RespondOrdinary request

    type private Backend =
        { agentProcess: Process
          stdout: Task<string>
          stderr: Task<string>
          logPath: string
          mutable finished: bool }

    let private processStart executable arguments workspace environment =
        let info = ProcessStartInfo(executable)

        for argument in arguments do
            info.ArgumentList.Add argument

        info.WorkingDirectory <- workspace
        info.UseShellExecute <- false
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true

        for KeyValue(key, value) in environment do
            info.Environment[key] <- value

        info

    let private finishBackend backend =
        if not backend.finished then
            backend.finished <- true

            try
                let stdout = backend.stdout.GetAwaiter().GetResult()
                let stderr = backend.stderr.GetAwaiter().GetResult()
                File.WriteAllText(backend.logPath, stdout + "\n--- stderr ---\n" + stderr)
            finally
                backend.agentProcess.Dispose()

    let private stopBackend backend =
        if not backend.finished then
            if not backend.agentProcess.HasExited then
                backend.agentProcess.Kill(true)
                backend.agentProcess.WaitForExit(5000) |> ignore

            finishBackend backend

    let private startBackend app workspace environment logPath =
        let info =
            processStart "dotnet" [ app; "serve"; "--idle-exit" ] workspace environment

        let agentProcess =
            Process.Start info
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failwith "Could not start backend")

        agentProcess.StandardInput.Close()

        { agentProcess = agentProcess
          stdout = agentProcess.StandardOutput.ReadToEndAsync()
          stderr = agentProcess.StandardError.ReadToEndAsync()
          logPath = logPath
          finished = false }

    let private waitBackend (backend: Backend) (timeout: TimeSpan) =
        if not (backend.agentProcess.WaitForExit(max 1 (int (timeout.TotalMilliseconds)))) then
            stopBackend backend
            failwithf "Backend did not reach idle exit; see %s" backend.logPath

        let exitCode = backend.agentProcess.ExitCode
        finishBackend backend
        required (exitCode = 0) (sprintf "Backend exited with %d; see %s" exitCode backend.logPath)

    let private waitSocketReady (socketPath: string) (workspace: string) (backend: Backend) =
        let deadline = DateTime.UtcNow.AddSeconds 20.0
        let mutable ready: Socket option = None
        let mutable lastError = ""

        while ready.IsNone && DateTime.UtcNow < deadline do
            required (not backend.agentProcess.HasExited) "Backend exited before socket readiness"

            let socket =
                new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

            try
                socket.Connect(UnixDomainSocketEndPoint socketPath)
                socket.ReceiveTimeout <- 2000
                let identity = "eval-ready-" + Guid.NewGuid().ToString("N")

                let request =
                    ClientProtocol.encode (Request.Initialize(identity, Path.GetFullPath workspace))
                    + "\n"

                socket.Send(Encoding.UTF8.GetBytes request) |> ignore
                let buffer = Array.zeroCreate<byte> 4096
                let mutable response = ""
                let attemptDeadline = DateTime.UtcNow.AddSeconds 2.0

                while ready.IsNone && DateTime.UtcNow < attemptDeadline do
                    try
                        let count = socket.Receive buffer
                        required (count > 0) "Backend closed the readiness connection"
                        response <- response + Encoding.UTF8.GetString(buffer, 0, count)

                        for line in response.Split('\n') do
                            if not (String.IsNullOrWhiteSpace line) then
                                try
                                    use parsed = JsonDocument.Parse line
                                    let notice = parsed.RootElement

                                    if (optional notice "id" |> Option.map str) = Some identity then
                                        match field notice "kind" with
                                        | "ready" -> ready <- Some socket
                                        | "problem" -> failwith (field notice "text")
                                        | _ -> ()
                                with :? JsonException ->
                                    ()
                    with :? SocketException ->
                        ()

                if ready.IsNone then
                    lastError <- "Backend did not acknowledge initialization"
            with
            | :? SocketException as error -> lastError <- error.Message
            | :? IOException as error -> lastError <- error.Message

            if ready.IsNone then
                socket.Dispose()
                Thread.Sleep 50

        ready
        |> Option.defaultWith (fun () ->
            failwithf "Backend socket did not become ready within 20 seconds: %s" lastError)

    let private openClient (app: string) (workspace: string) environment (request: string) (logPath: string) =
        use agentProcess =
            Process.Start(processStart "dotnet" [ app; "open" ] workspace environment)
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failwith "Could not start open client")

        agentProcess.StandardInput.WriteLine request
        agentProcess.StandardInput.Close()
        let stdout = agentProcess.StandardOutput.ReadToEndAsync()
        let stderr = agentProcess.StandardError.ReadToEndAsync()

        if not (agentProcess.WaitForExit 15000) then
            agentProcess.Kill true
            failwithf "open client timed out; see %s" logPath

        let outText, errText =
            stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult()

        File.WriteAllText(logPath, outText + "\n--- stderr ---\n" + errText)

        required
            (agentProcess.ExitCode = 0)
            (sprintf "open client failed with %d; see %s" agentProcess.ExitCode logPath)

        let expectedKind, identity =
            use parsed = JsonDocument.Parse request
            let kind = field parsed.RootElement "kind"

            (if kind = "message" || kind = "control" then
                 "accepted"
             else
                 kind),
            field parsed.RootElement "id"

        let events =
            outText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun line ->
                use parsed = JsonDocument.Parse line
                parsed.RootElement.Clone())

        required
            (events |> Array.forall (fun event -> field event "kind" <> "problem"))
            (sprintf "open client received a protocol problem; see %s" logPath)

        required
            (events
             |> Array.exists (fun event -> field event "kind" = expectedKind && field event "id" = identity))
            (sprintf "open client did not receive %s for %s; see %s" expectedKind identity logPath)

    let private waitCallsSettled databasePath =
        let deadline = DateTime.UtcNow.AddSeconds 10.0

        use connection =
            new SqliteConnection(
                SqliteConnectionStringBuilder(
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                )
                    .ToString()
            )

        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT COUNT(*) FROM calls WHERE kind <> 'model' AND state <> 'settled'"

        while Convert.ToInt32(command.ExecuteScalar()) <> 0 do
            required (DateTime.UtcNow < deadline) "Non-model Calls did not settle before interruption"
            Thread.Sleep 10

    let run (repo: string) (taskDirectory: string) : int =
        let mutable backend: Backend option = None
        let mutable readiness: Socket option = None
        let mutable listener: HttpListener option = None
        let mutable serverTask: Task option = None
        use interruptionRequested = new ManualResetEventSlim(false)
        use restartReady = new ManualResetEventSlim(false)

        let execute () =
            use task =
                JsonDocument.Parse(File.ReadAllText(Path.Combine(taskDirectory, "task.json")))

            let taskId = field task.RootElement "id"
            let timeoutSeconds = (prop task.RootElement "timeoutSeconds").GetInt32()
            let objective = Console.In.ReadToEnd()
            let fixture = Fixture taskId
            let workspace = Environment.CurrentDirectory

            let dataHome =
                Environment.GetEnvironmentVariable "XDG_DATA_HOME"
                |> Option.ofObj
                |> Option.defaultWith (fun () -> failwith "XDG_DATA_HOME is required")

            let data = Path.Combine(dataHome, "galatea")
            Directory.CreateDirectory data |> ignore

            let app =
                Path.Combine(Path.GetFullPath repo, "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll")

            use probe = new TcpListener(IPAddress.Loopback, 0)
            probe.Start()
            let port = (probe.LocalEndpoint :?> IPEndPoint).Port
            probe.Stop()
            let server = new HttpListener()
            server.Prefixes.Add(sprintf "http://127.0.0.1:%d/" port)
            server.Start()
            listener <- Some server

            let handle (context: HttpListenerContext) =
                try
                    let url =
                        context.Request.Url
                        |> Option.ofObj
                        |> Option.defaultWith (fun () -> failwith "Provider request URL is missing")

                    required (url.AbsolutePath = "/v1/responses") "Unexpected provider endpoint"

                    required
                        (context.Request.ContentLength64 > 0L
                         && context.Request.ContentLength64 <= 1_048_576L)
                        "Invalid provider request length"

                    use reader = new StreamReader(context.Request.InputStream, Encoding.UTF8)
                    use payload = JsonDocument.Parse(reader.ReadToEnd())
                    let request = payload.RootElement

                    if taskId = "interrupted-summary" then
                        lock fixture.Gate (fun () ->
                            if
                                fixture.Step = 1
                                && (resultFor request "read_0").IsSome
                                && not interruptionRequested.IsSet
                            then
                                interruptionRequested.Set())

                    if
                        interruptionRequested.IsSet
                        && not restartReady.IsSet
                        && taskId = "interrupted-summary"
                    then
                        required (restartReady.Wait 30000) "Agent was not restarted after the controlled interruption"
                        context.Response.Abort()
                    else
                        let output = lock fixture.Gate (fun () -> fixture.Respond request)

                        let response =
                            json
                                {| id = sprintf "fixture-%d" fixture.Step
                                   status = "completed"
                                   output = output
                                   usage =
                                    {| input_tokens = 10
                                       output_tokens = 10 |} |}

                        let bytes = Encoding.UTF8.GetBytes response
                        context.Response.ContentType <- "application/json"
                        context.Response.ContentLength64 <- int64 bytes.Length
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length)
                        context.Response.Close()
                with error ->
                    lock fixture.Gate (fun () -> fixture.MarkFailure error.Message)

                    try
                        let bytes = Encoding.UTF8.GetBytes(json {| error = {| message = error.Message |} |})
                        context.Response.StatusCode <- 400
                        context.Response.ContentType <- "application/json"
                        context.Response.ContentLength64 <- int64 bytes.Length
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length)
                        context.Response.Close()
                    with _ ->
                        ()

            serverTask <-
                Some(
                    Task.Run(fun () ->
                        try
                            while server.IsListening do
                                let context = server.GetContext()
                                Task.Run(fun () -> handle context) |> ignore
                        with
                        | :? HttpListenerException -> ()
                        | :? ObjectDisposedException -> ())
                )

            File.WriteAllText(
                Path.Combine(data, "config.json"),
                json
                    {| model =
                        {| kind = "openai-responses"
                           model = "scripted-fixture"
                           key_env = "GALATEA_FIXTURE_KEY"
                           max_tokens = 1024
                           base_url = sprintf "http://127.0.0.1:%d/v1" port |} |}
            )

            let environment = [ "GALATEA_FIXTURE_KEY", "local-fixture" ] |> Map.ofList
            let deadline = DateTime.UtcNow.AddSeconds(float timeoutSeconds - 5.0)
            let firstLog = Path.Combine(data, "backend-first.log")
            let first = startBackend app workspace environment firstLog
            backend <- Some first
            readiness <- Some(waitSocketReady (Path.Combine(data, "clients.socket")) workspace first)

            let objectiveRequest =
                ClientProtocol.encode (
                    Request.Message
                        { id = "scripted-objective"
                          session = Some "scripted-session"
                          session_id = None
                          text = objective
                          workdir = None
                          attachments = []
                          captures = []
                          model = None
                          reasoning_effort = None
                          context_only = false
                          capture = None }
                )

            openClient app workspace environment objectiveRequest (Path.Combine(data, "open-initial.log"))
            readiness.Value.Dispose()
            readiness <- None

            if taskId = "interrupted-summary" then
                required (interruptionRequested.Wait 45000) "First backend did not reach the controlled interruption"
                waitCallsSettled (Path.Combine(data, "store/agent.sqlite"))
                stopBackend first
                backend <- None
                restartReady.Set()
                required (DateTime.UtcNow < deadline) "No time remains for backend recovery"
                let restartedLog = Path.Combine(data, "backend-restarted.log")
                let restarted = startBackend app workspace environment restartedLog
                backend <- Some restarted
                readiness <- Some(waitSocketReady (Path.Combine(data, "clients.socket")) workspace restarted)

                openClient
                    app
                    workspace
                    environment
                    (ClientProtocol.encode (
                        Request.Sessions(
                            "restart-ready",
                            JsonSerializer.SerializeToElement
                                {| kind = "sessions"
                                   id = "restart-ready" |}
                        )
                    ))
                    (Path.Combine(data, "open-restart-check.log"))

                readiness.Value.Dispose()
                readiness <- None
                waitBackend restarted (deadline - DateTime.UtcNow)
                backend <- None

                printfn
                    "Interrupted the backend during a model request and restarted the same store without resending the objective."
            else
                waitBackend first (deadline - DateTime.UtcNow)
                backend <- None

            required (fixture.Failure.IsNone && fixture.Finished) ("Scripted fixture failed: " + fixture.State)
            0

        try
            try
                execute ()
            with error ->
                eprintfn "Scripted fixture failed: %s" error.Message
                2
        finally
            readiness |> Option.iter _.Dispose()
            restartReady.Set()
            backend |> Option.iter stopBackend

            listener
            |> Option.iter (fun server ->
                server.Stop()
                server.Close())

            serverTask |> Option.iter (fun task -> task.Wait(5000) |> ignore)
