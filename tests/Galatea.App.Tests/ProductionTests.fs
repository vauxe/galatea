module Galatea.App.ProductionTests

open System
open System.Collections.Concurrent
open System.Globalization
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private freePort () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    listener.Stop()
    port

let private transitionWire identity transition =
    let arguments = JsonSerializer.Serialize transition

    sprintf
        "data: {\"id\":%s,\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_target\",\"type\":\"function\",\"function\":{\"name\":\"galatea_transition\",\"arguments\":%s}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":3}}\n\ndata: [DONE]\n\n"
        (JsonSerializer.Serialize identity)
        arguments

let private withProviderResponses
    (responses: (int * string) list)
    (action: string -> ConcurrentQueue<string * string option> -> unit)
    =
    let prefix = sprintf "http://localhost:%d/" (freePort ())
    use listener = new HttpListener()
    listener.Prefixes.Add prefix
    listener.Start()
    let requests = ConcurrentQueue<string * string option>()

    let server =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    for status, reply in responses do
                        let! context = listener.GetContextAsync()
                        use reader = new StreamReader(context.Request.InputStream)

                        requests.Enqueue(reader.ReadToEnd(), context.Request.Headers["Authorization"] |> Option.ofObj)

                        context.Response.StatusCode <- status

                        if not (String.IsNullOrEmpty reply) then
                            context.Response.ContentType <- "text/event-stream"
                            let bytes = Encoding.UTF8.GetBytes reply
                            do! context.Response.OutputStream.WriteAsync(bytes.AsMemory())

                        context.Response.OutputStream.Close()
                })
        )

    try
        action (prefix.TrimEnd '/') requests

        if not (server.Wait(TimeSpan.FromSeconds 5.0)) then
            failtest "configured provider did not receive the expected target calls"

        server.GetAwaiter().GetResult()
    finally
        listener.Stop()

let private withProviderServer replies action =
    replies
    |> List.map (fun reply -> 200, reply)
    |> fun responses -> withProviderResponses responses action

let private run (agentDirectory: string) (mode: string) (inputText: string) =
    let options =
        Cli.parse [| mode; "--agent"; agentDirectory |]
        |> requireOk "target production CLI"

    use input = new MemoryStream(Encoding.UTF8.GetBytes inputText)
    use stdout = new StringWriter(CultureInfo.InvariantCulture)
    use stderr = new StringWriter(CultureInfo.InvariantCulture)

    App.run (Wiring.services ()) agentDirectory options input stdout stderr CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "target production run"
    |> ignore

    stdout.ToString()

let private outputText (output: string) =
    let line =
        output.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.exactlyOne

    use document = JsonDocument.Parse line
    document.RootElement.GetProperty("text").GetString()

let ``production stub and configured provider share the target runtime wiring`` () =
    let agentDirectory =
        Path.Combine(Path.GetTempPath(), "galatea-production-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory agentDirectory |> ignore

    try
        File.WriteAllText(Path.Combine(agentDirectory, "config.json"), "{\"model\":{\"kind\":\"stub\"}}")
        File.WriteAllText(Path.Combine(agentDirectory, "seed.md"), "Be exact.")

        let stubOutput = run agentDirectory "create" "stub reply\n"
        Expect.equal (outputText stubOutput) "stub reply" "the production stub uses the target cadence"
        File.Delete(Path.Combine(agentDirectory, "seed.md"))

        let skillDirectory = Path.Combine(agentDirectory, "skills", "exact")
        Directory.CreateDirectory skillDirectory |> ignore

        File.WriteAllText(
            Path.Combine(skillDirectory, "SKILL.md"),
            "---\nname: exact\ndescription: Load exact project instructions.\n---\n\n# Exact\n\nPreserve exact evidence.\n"
        )

        let replies =
            [ transitionWire "startup" "{\"state_changes\":[],\"actions\":[]}"
              transitionWire
                  "input"
                  "{\"state_changes\":[],\"actions\":[{\"type\":\"reply\",\"content\":[{\"type\":\"text\",\"text\":\"configured reply\"}]}]}" ]

        withProviderServer replies (fun baseUrl requests ->
            let keyEnvironment = "GALATEA_TARGET_PRODUCTION_TEST_KEY"
            let previous = Environment.GetEnvironmentVariable keyEnvironment

            try
                Environment.SetEnvironmentVariable(keyEnvironment, "target-production-key")

                let config =
                    JsonSerializer.Serialize
                        {| limits = {| max_tools = 128 |}
                           model =
                            {| kind = "openai-chat"
                               account = "target-production-account"
                               model = "target-production-model"
                               base_url = baseUrl
                               key_env = keyEnvironment |} |}

                File.WriteAllText(Path.Combine(agentDirectory, "config.json"), config)
                let providerOutput = run agentDirectory "open" "provider input\n"

                Expect.equal
                    (outputText providerOutput)
                    "configured reply"
                    "the configured provider commits through the same target runtime"

                let captured = requests |> Seq.toArray
                Expect.equal captured.Length 2 "startup and input each make one bounded provider call"

                let bodies = captured |> Array.map fst |> String.concat "\n"
                Expect.stringContains bodies "galatea_transition" "the target proposal contract is the only model tool"
                Expect.stringContains bodies "tool_name=status" "configured target state tools are published"
                Expect.stringContains bodies "tool_name=skill" "a valid Agent Skill publishes the bounded skill tool"

                for _, authorization in captured do
                    Expect.equal
                        authorization
                        (Some "Bearer target-production-key")
                        "the configured provider uses only its selected credential"
            finally
                Environment.SetEnvironmentVariable(keyEnvironment, previous))
    finally
        if Directory.Exists agentDirectory then
            Directory.Delete(agentDirectory, true)

let ``transient provider loss retries without restarting the host`` () =
    let agentDirectory =
        Path.Combine(Path.GetTempPath(), "galatea-production-retry-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory agentDirectory |> ignore

    try
        File.WriteAllText(Path.Combine(agentDirectory, "seed.md"), "Be exact.")

        let responses =
            [ 503, "temporary provider failure"
              200, transitionWire "startup-retry" "{\"state_changes\":[],\"actions\":[]}"
              200,
              transitionWire
                  "input-retry"
                  "{\"state_changes\":[],\"actions\":[{\"type\":\"reply\",\"content\":[{\"type\":\"text\",\"text\":\"recovered reply\"}]}]}" ]

        withProviderResponses responses (fun baseUrl requests ->
            let keyEnvironment = "GALATEA_TARGET_RETRY_TEST_KEY"
            let previous = Environment.GetEnvironmentVariable keyEnvironment

            try
                Environment.SetEnvironmentVariable(keyEnvironment, "target-retry-key")

                let config =
                    JsonSerializer.Serialize
                        {| model =
                            {| kind = "openai-chat"
                               account = "target-retry-account"
                               model = "target-retry-model"
                               base_url = baseUrl
                               key_env = keyEnvironment |} |}

                File.WriteAllText(Path.Combine(agentDirectory, "config.json"), config)
                let output = run agentDirectory "create" "retry input\n"

                Expect.equal (outputText output) "recovered reply" "the same host completes work after provider loss"
                Expect.equal requests.Count 3 "startup retry and input complete in one host run"
            finally
                Environment.SetEnvironmentVariable(keyEnvironment, previous))
    finally
        if Directory.Exists agentDirectory then
            Directory.Delete(agentDirectory, true)

let tests =
    testList
        "Galatea.App.ProductionTests"
        [ testList
              "e2e"
              [ testCase
                    "production stub and configured provider share the target runtime wiring"
                    ``production stub and configured provider share the target runtime wiring``
                testCase
                    "transient provider loss retries without restarting the host"
                    ``transient provider loss retries without restarting the host`` ] ]
