module Galatea.App.ProjectConfigurationTests

open System
open System.IO
open System.Text
open System.Text.Json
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

let private run directory requests : JsonElement list =
    use input =
        new MemoryStream(Encoding.UTF8.GetBytes(String.concat "\n" requests + "\n"))

    use output = new StringWriter()

    BackendFixture.run directory input output CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> ok

    output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.map parse
    |> Array.toList

let private message id selector workdir (model: string option) =
    JsonSerializer.Serialize
        {| kind = "message"
           id = id
           session = selector
           workdir = workdir
           model = model
           text = "saved context"
           context_only = true |}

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
          testCase "file tools can read project configuration but cannot patch it"
          <| fun () ->
              temporary (fun root ->
                  let path = writeProject root "{}"
                  let authority = LocalAuthority.tryCreate root [] |> ok

                  LocalFileOpen.openPath
                      FileTools.limits
                      authority
                      root
                      { path = path
                        offset = 0L
                        maximumBytes = None }
                  |> ok
                  |> ignore

                  let patch =
                      { changes = [ LocalPatchChange.Delete(path, ContentDigest.compute (Utf8.encode "{}")) ] }

                  match LocalFilePatch.applyPatch FileTools.limits authority root patch with
                  | LocalPatchOutcome.Refused error ->
                      Expect.equal error.reason LocalFileFailure.Excluded "protected directory"
                  | result -> failtestf "Project configuration patch was not refused: %A" result

                  Expect.equal (File.ReadAllText path) "{}" "configuration unchanged")
          testCase "separately granted user notes beneath .galatea remain writable"
          <| fun () ->
              temporary (fun root ->
                  let notes = Path.Combine(root, ".galatea", "notes")
                  Directory.CreateDirectory notes |> ignore
                  let authority = LocalAuthority.tryCreate notes [] |> ok

                  match
                      LocalFilePatch.applyPatch
                          FileTools.limits
                          authority
                          notes
                          { changes = [ LocalPatchChange.Create("plan.md", "plan") ] }
                  with
                  | LocalPatchOutcome.Applied _ ->
                      Expect.equal
                          (File.ReadAllText(Path.Combine(notes, "plan.md")))
                          "plan"
                          "notes are an explicit resource"
                  | result -> failtestf "Notes patch failed: %A" result)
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
                      ClientSettings.handle home configuration (SettingsRequest.ofJson SettingsOperation.Get request)
                      |> ok

                  Expect.equal view.project.Value.model "project-model" "project projection"

                  Expect.equal view.effective.model configuration.model.model "global remains global"

                  Expect.isFalse view.restart_required "project defaults do not require host restart")
          testCase "one host applies independent project defaults and preserves existing bindings and redelivery"
          <| fun () ->
              temporary (fun root ->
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

                  let initial =
                      run
                          home
                          [ first
                            message "second" "b" b (Some fallback.model)
                            explicit
                            """{"kind":"sessions","id":"initial"}""" ]
                      |> sessions

                  Expect.equal (initial["a"].GetProperty("reasoning_effort").GetString()) "high" "project A default"
                  Expect.equal (initial["b"].GetProperty("reasoning_effort").GetString()) "low" "project B default"
                  Expect.equal (initial["b"].GetProperty("model").GetString()) fallback.model "explicit model wins"

                  Expect.equal
                      (initial["c"].GetProperty("reasoning_effort").GetString())
                      "medium"
                      "explicit effort wins"

                  writeProject a "{" |> ignore

                  let resumed =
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

                  Expect.isFalse (current.ContainsKey "new") "invalid configuration cannot create a Session")
          testCase "accepted session-id messages retain their receipts after close"
          <| fun () ->
              temporary (fun root ->
                  let home = Path.Combine(root, "home")
                  AgentDirectory.initialize home
                  run home [ message "create" "main" root None ] |> ignore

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

                  run home [ admitted; close ] |> ignore
                  let events = run home [ admitted; admitted.Replace("saved", "new") ]

                  let responses =
                      events
                      |> List.filter (fun item ->
                          let kind = item.GetProperty("kind").GetString()
                          kind = "accepted" || kind = "problem")

                  Expect.equal
                      (responses |> List.map (fun item -> item.GetProperty("kind").GetString()))
                      [ "accepted"; "problem" ]
                      "receipts survive close while new input remains refused") ]
