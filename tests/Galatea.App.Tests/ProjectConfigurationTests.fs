module Galatea.App.ProjectConfigurationTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Galatea.Protocol
open Expecto
open Galatea.Core

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private temporary action =
    let root = Path.Combine(Path.GetTempPath(), "gp-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private temporaryAsync action =
    task {
        let root = Path.Combine(Path.GetTempPath(), "gp-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory root |> ignore

        try
            return! action root
        finally
            Directory.Delete(root, true)
    }


let private writeProject workdir (text: string) =
    let directory = Path.Combine(workdir, ".galatea")
    Directory.CreateDirectory directory |> ignore
    let path = Path.Combine(directory, "config.json")
    File.WriteAllText(path, text)
    path

let private fallback =
    (Config.parse """{"model":{"kind":"stub","reasoning_effort":"low"}}""" |> ok).model

let private parse (text: string) =
    use document = JsonDocument.Parse text
    document.RootElement.Clone()

let private run directory requests : System.Threading.Tasks.Task<JsonElement list> =
    task {
        return!
            task {
                use input =
                    new MemoryStream(Encoding.UTF8.GetBytes(String.concat "\n" requests + "\n"))

                use output = new StringWriter()
                let! awaited1 = BackendFixture.run directory input output CancellationToken.None
                awaited1 |> ok

                return
                    output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map parse
                    |> Array.toList
            }

    }

let private message id selector workdir (model: string option) =
    let root = JsonObject()
    root["kind"] <- JsonValue.Create "message"
    root["id"] <- JsonValue.Create(id: string)
    root["session"] <- JsonValue.Create(selector: string)
    root["workdir"] <- JsonValue.Create(workdir: string)
    root["text"] <- JsonValue.Create "saved context"
    root["context_only"] <- JsonValue.Create true

    model |> Option.iter (fun value -> root["model"] <- JsonValue.Create value)
    root.ToJsonString()

let private sessions (events: JsonElement list) =
    events
    |> List.find (fun item -> item.GetProperty("kind").GetString() = "sessions")
    |> _.GetProperty("items").GetProperty("entries").EnumerateArray()
    |> Seq.map (fun item -> item.GetProperty("selector").GetString(), item.GetProperty("binding"))
    |> Map.ofSeq

let tests =
    testList
        "project configuration/integration"
        [ testCase "project defaults preserve provider settings and use only the selected directory"
          <| fun () ->
              temporary (fun root ->
                  let home = Path.Combine(root, "home")
                  Expect.equal (Config.projectModel home root fallback |> ok) fallback "missing config inherits"
                  Expect.isFalse (Directory.Exists(Path.Combine(root, ".galatea"))) "query does not create config"

                  writeProject root """{"model":"project-model","reasoning_effort":"high"}"""
                  |> ignore

                  let chosen = Config.projectModel home root fallback |> ok
                  Expect.equal chosen.model "project-model" "project model"
                  Expect.equal chosen.reasoningEffort (Some "high") "project effort"

                  Expect.equal
                      { chosen with
                          model = fallback.model
                          reasoningEffort = fallback.reasoningEffort }
                      fallback
                      "provider remains global"

                  let child = Path.Combine(root, "child")
                  Directory.CreateDirectory child |> ignore
                  Expect.equal (Config.projectModel home child fallback |> ok) fallback "no parent discovery"

                  for home in
                      [ Path.Combine(root, ".galatea")
                        Path.Combine(root, ".galatea") + string Path.DirectorySeparatorChar ] do
                      Expect.equal
                          (Config.projectModel home root fallback |> ok)
                          fallback
                          "user home is not a project layer")
          testCase "invalid project configuration fails without falling back"
          <| fun () ->
              temporary (fun root ->
                  for raw in
                      [ """{"model":""}"""
                        """{"reasoning_effort":null}"""
                        """{"model":"first","model":"second"}"""
                        """{"base_url":"https://example.test"}"""
                        """{"tools":{}}"""
                        """{"tools":{"host_execution":true}}"""
                        "{" ] do
                      writeProject root raw |> ignore
                      Expect.isError (Config.projectModel (Path.Combine(root, "home")) root fallback) raw

                  writeProject root (String.replicate 65_537 " ") |> ignore
                  Expect.isError (Config.projectModel (Path.Combine(root, "home")) root fallback) "bounded file")
          testCase "linked project configuration is refused"
          <| fun () ->
              if not (OperatingSystem.IsWindows()) then
                  temporary (fun root ->
                      let external = Path.Combine(root, "external")
                      Directory.CreateDirectory external |> ignore
                      File.WriteAllText(Path.Combine(external, "config.json"), "{}")
                      Directory.CreateSymbolicLink(Path.Combine(root, ".galatea"), external) |> ignore
                      Expect.isError (Config.projectModel (Path.Combine(root, "home")) root fallback) "directory link")
          testCase "Settings exposes project defaults without replacing user settings"
          <| fun () ->
              temporary (fun root ->
                  let home = Path.Combine(root, "home")
                  AgentDirectory.initialize home

                  writeProject root """{"model":"project-model","reasoning_effort":"high"}"""
                  |> ignore

                  let configuration = Config.load home |> ok

                  let request =
                      JsonSerializer.Serialize {| operation = "get"; workdir = root |} |> parse

                  let view =
                      ClientSettings.handle
                          home
                          configuration
                          (JsonFixture.withRequestHead "settings" [] request
                           |> SettingsRequest.decode
                           |> ok)
                      |> ok

                  Expect.equal view.project.Value.model "project-model" "project projection"

                  Expect.equal view.effective.model configuration.model.model "global remains global"

                  Expect.isFalse view.restart_required "project defaults do not require host restart")
          testCaseTask "one host applies independent project defaults and preserves existing bindings and redelivery"
          <| fun () ->
              task {
                  do!
                      temporaryAsync (fun root ->
                          task {
                              let home = Path.Combine(root, "home")
                              let a, b = Path.Combine(root, "a"), Path.Combine(root, "b")
                              writeProject a """{"reasoning_effort":"high"}""" |> ignore
                              writeProject b """{"model":"unavailable","reasoning_effort":"low"}""" |> ignore
                              AgentDirectory.initialize home
                              let first = message "first" "a" a None

                              let explicit =
                                  JsonSerializer.Serialize
                                      {| kind = "message"
                                         id = "explicit"
                                         session = "c"
                                         workdir = b
                                         model = fallback.model
                                         reasoning_effort = "medium"
                                         text = "saved context"
                                         context_only = true |}

                              let! awaited3 =
                                  run
                                      home
                                      [ first
                                        message "second" "b" b (Some fallback.model)
                                        explicit
                                        """{"kind":"sessions","id":"initial"}""" ]

                              let initial = awaited3 |> sessions

                              Expect.equal
                                  (initial["a"].GetProperty("reasoning_effort").GetString())
                                  "high"
                                  "project A default"

                              Expect.equal
                                  (initial["b"].GetProperty("reasoning_effort").GetString())
                                  "low"
                                  "project B default"

                              Expect.equal
                                  (initial["b"].GetProperty("model").GetString())
                                  fallback.model
                                  "explicit model wins"

                              Expect.equal
                                  (initial["c"].GetProperty("reasoning_effort").GetString())
                                  "medium"
                                  "explicit effort wins"

                              writeProject a "{" |> ignore

                              let! resumed =
                                  run
                                      home
                                      [ first
                                        explicit
                                        explicit.Replace("medium", "high")
                                        explicit.Replace("explicit", "new-selection")
                                        """{"kind":"message","id":"followup","session":"a","text":"saved context","context_only":true}"""
                                        message "invalid" "new" a None
                                        """{"kind":"sessions","id":"resumed"}""" ]


                              Expect.isTrue
                                  (resumed
                                   |> List.exists (fun item ->
                                       item.GetProperty("kind").GetString() = "accepted"
                                       && item.GetProperty("id").GetString() = "first"))
                                  "redelivery does not reread configuration"

                              let explicitEvents =
                                  resumed
                                  |> List.filter (fun item ->
                                      let hasId, id = item.TryGetProperty "id"
                                      hasId && id.GetString() = "explicit")

                              Expect.equal
                                  (explicitEvents |> List.map (fun item -> item.GetProperty("kind").GetString()))
                                  [ "accepted"; "problem" ]
                                  "identical explicit selection is redelivered; changed selection conflicts"

                              Expect.isTrue
                                  (resumed
                                   |> List.exists (fun item ->
                                       item.GetProperty("kind").GetString() = "problem"
                                       && item.GetProperty("id").GetString() = "new-selection"))
                                  "new requests cannot select a model on an existing Session"

                              Expect.isTrue
                                  (resumed
                                   |> List.exists (fun item ->
                                       item.GetProperty("kind").GetString() = "accepted"
                                       && item.GetProperty("id").GetString() = "followup"))
                                  "existing Session accepts new input without preparing project defaults"

                              let current = sessions resumed

                              Expect.equal
                                  (current["a"].GetProperty("reasoning_effort").GetString())
                                  "high"
                                  "saved binding survives changes and restart"

                              return
                                  Expect.isFalse
                                      (current.ContainsKey "new")
                                      "invalid configuration cannot create a Session"
                          })
              }
          testCaseTask "accepted session-id messages retain their receipts after close"
          <| fun () ->
              task {
                  do!
                      temporaryAsync (fun root ->
                          task {
                              let home = Path.Combine(root, "home")
                              AgentDirectory.initialize home
                              let! awaited5 = run home [ message "create" "main" root None ]
                              awaited5 |> ignore
                              let session = SessionId.ofSelector "main" |> ok |> SessionId.toText

                              let admitted =
                                  JsonSerializer.Serialize
                                      {| kind = "message"
                                         id = "saved"
                                         session_id = session
                                         text = "saved context"
                                         context_only = true |}

                              let close =
                                  JsonSerializer.Serialize
                                      {| kind = "control"
                                         id = "close"
                                         session = session
                                         control = "close" |}

                              let! awaited6 = run home [ admitted; close ]
                              awaited6 |> ignore
                              let! events = run home [ admitted; admitted.Replace("saved", "new") ]

                              let responses =
                                  events
                                  |> List.filter (fun item ->
                                      let kind = item.GetProperty("kind").GetString()
                                      kind = "accepted" || kind = "problem")

                              return
                                  Expect.equal
                                      (responses |> List.map (fun item -> item.GetProperty("kind").GetString()))
                                      [ "accepted"; "problem" ]
                                      "receipts survive close while new input remains refused"
                          })
              } ]
