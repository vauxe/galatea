module Galatea.App.ClientSettingsTests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Expecto
open Galatea.App
open Galatea.Protocol

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private request (text: string) =
    use json = JsonDocument.Parse text in json.RootElement.Clone()

let private handle root effective (request: JsonElement) =
    try
        match
            RequestOperation.parse
                "settings"
                (request.GetProperty("operation").GetString() |> Option.ofObj |> Option.get)
        with
        | RequestOperation.Settings operation ->
            ClientSettings.handle root effective (SettingsRequest.ofJson operation request)
            |> Result.map JsonSerializer.SerializeToElement
        | _ -> failtest "Expected a settings operation."
    with failure ->
        Error failure.Message

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-client-settings-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let private integrationTests =
    testList
        "integration"
        [ testCase "validated default edit is atomic, versioned and requires restart"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")

                  File.WriteAllText(
                      path,
                      """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""
                  )

                  let effective = Config.load root |> ok

                  let shown = handle root effective (request """{"operation":"get"}""") |> ok

                  let previous = shown.GetProperty("version").GetString()

                  Expect.equal
                      (shown.GetProperty("saved").GetProperty("key_env").GetString())
                      "TEST_API_KEY"
                      "only credential name shown"

                  let edit =
                      JsonSerializer.Serialize
                          {| operation = "set_defaults"
                             expected_version = previous
                             values = {| model = "second" |} |}

                  let updated = handle root effective (request edit) |> ok

                  Expect.isTrue
                      (updated.GetProperty("restart_required").GetBoolean())
                      "running configuration distinguished"

                  Expect.equal (updated.GetProperty("saved").GetProperty("model").GetString()) "second" "saved value"

                  Expect.equal
                      (updated.GetProperty("effective").GetProperty("model").GetString())
                      "first"
                      "effective value"

                  Expect.equal ((Config.load root |> ok).model.model) "second" "valid config on disk"
                  Expect.isError (handle root effective (request edit)) "stale version rejected"
                  Expect.equal ((Config.load root |> ok).model.model) "second" "stale write left file unchanged")
          testCase "invalid provider and raw credential fields do not replace configuration"
          <| fun () ->
              temporary (fun root ->
                  let path = Path.Combine(root, "config.json")

                  let original =
                      """{"model":{"kind":"openai-responses","model":"first","key_env":"TEST_API_KEY"}}"""

                  File.WriteAllText(path, original)
                  let effective = Config.load root |> ok

                  let shown = handle root effective (request """{"operation":"get"}""") |> ok

                  let version = shown.GetProperty("version").GetString()

                  let edit field valueJson =
                      "{\"operation\":\"set_defaults\",\"expected_version\":\""
                      + version
                      + "\",\"values\":{\""
                      + field
                      + "\":"
                      + valueJson
                      + "}}"
                      |> request
                      |> handle root effective

                  Expect.isError (edit "key_env" "\"raw value with spaces\"") "credential must be an environment name"
                  Expect.isError (edit "api_key" "\"secret\"") "raw credential field refused"
                  Expect.isError (edit "context_window" "-1") "invalid model limit refused"
                  Expect.equal (File.ReadAllText path) original "failed edits preserve original bytes")
          testCase "initial provider setup applies related fields together"
          <| fun () ->
              temporary (fun root ->
                  File.WriteAllText(Path.Combine(root, "config.json"), """{"model":{"kind":"stub"}}""")
                  let effective = Config.load root |> ok

                  let shown = handle root effective (request """{"operation":"get"}""") |> ok

                  let version = shown.GetProperty("version").GetString()

                  let change =
                      JsonSerializer.Serialize
                          {| operation = "set_defaults"
                             expected_version = version
                             values =
                              {| kind = "openai-responses"
                                 model = "chosen-model"
                                 key_env = "MY_API_KEY" |} |}

                  let updated = handle root effective (request change) |> ok

                  Expect.equal
                      (updated.GetProperty("saved").GetProperty("kind").GetString())
                      "openai-responses"
                      "provider selected"

                  Expect.equal
                      ((Config.load root |> ok).model.keyEnvironment)
                      (Some "MY_API_KEY")
                      "credential source saved"

                  Expect.isTrue (updated.GetProperty("restart_required").GetBoolean()) "restart required") ]

let private unitTests =
    testList
        "unit"
        [ testCase "settings operations and snapshots cross the wire without JSON state"
          <| fun () ->
              let requests =
                  [ SettingsRequest.Get(Some "/project")
                    SettingsRequest.SetDefaults(
                        "version",
                        [ SettingEdit.Model(Some "next")
                          SettingEdit.ReasoningEffort None
                          SettingEdit.MaxTokens(Some 512L)
                          SettingEdit.LocalEnabled(Some false) ]
                    )
                    SettingsRequest.Capabilities
                        { session_id = "session"
                          query = "files"
                          cursor = Some "cursor"
                          page_size = 17 } ]

              for settings in requests do
                  let value = Request.Settings("request", settings)

                  Expect.equal
                      (Protocol.decode 65536 (ClientProtocol.encode value))
                      (Ok value)
                      "request type survives wire encoding"

              let notification = Notification.Settings("request", SettingsFixtures.defaults)

              Expect.equal
                  (ClientProtocol.decode 65536 (Protocol.encode notification))
                  (Ok notification)
                  "complete snapshot survives wire encoding"

          testCase "settings decoding rejects omitted and malformed response fields"
          <| fun () ->
              let original = JsonSerializer.Serialize SettingsFixtures.defaults

              let remove parent name =
                  let node = JsonNode.Parse original |> Option.ofObj |> Option.get

                  let target =
                      if parent = "" then
                          node
                      else
                          node[parent] |> Option.ofObj |> Option.get

                  target.AsObject().Remove name |> ignore
                  JsonSerializer.SerializeToElement node

              for name in
                  [ "version"
                    "saved"
                    "effective"
                    "project"
                    "model_choices"
                    "reasoning_choices"
                    "reasoning_free_text"
                    "local"
                    "restart_required" ] do
                  Expect.isError (SettingsSnapshot.decode (remove "" name)) (name + " is required")

              for name in
                  [ "kind"
                    "model"
                    "base_url"
                    "key_env"
                    "auth_file"
                    "context_window"
                    "max_tokens"
                    "reasoning_effort" ] do
                  Expect.isError (SettingsSnapshot.decode (remove "saved" name)) (name + " cannot silently default")

              for name in [ "saved_enabled"; "saved_root"; "effective_enabled"; "effective_root" ] do
                  Expect.isError (SettingsSnapshot.decode (remove "local" name)) (name + " cannot silently default")

              for invalid in
                  [ original.Replace("\"restart_required\":false", "\"restart_required\":null")
                    original.Replace("\"model_choices\":[]", "\"model_choices\":[42]")
                    original.Replace("\"version\":", "\"extra\":true,\"version\":") ] do
                  Expect.isError (SettingsSnapshot.decode (request invalid)) "malformed data fails at the boundary"

          testCase "settings request fields and reply types match their operation"
          <| fun () ->
              for body in
                  [ """{"operation":"get","values":{"model":"bad"}}"""
                    """{"operation":"set_defaults","expected_version":"v","workdir":"/project","values":{"model":"x"}}"""
                    """{"operation":"set_defaults","expected_version":"v","values":{"max_tokens":"100"}}"""
                    """{"operation":"set_defaults","expected_version":"v","values":{"model":"x","model":"y"}}"""
                    """{"operation":"set_defaults","expected_version":"v","values":{"api_key":"secret"}}"""
                    """{"operation":"capabilities","session_id":"s","page_size":0}""" ] do
                  let wire = "{\"kind\":\"settings\",\"id\":\"r\"," + body.Substring(1)
                  Expect.isError (Protocol.decode 65536 wire) "unsupported fields or value types are refused"

              let get = Request.Settings("r", SettingsRequest.Get None)

              Expect.isFalse
                  (Response.matches get (Notification.Capabilities("r", QueryResponseFixtures.capabilities "s")))
                  "catalog replies cannot satisfy settings reads"

              let catalog =
                  Request.Settings(
                      "r",
                      SettingsRequest.Capabilities
                          { session_id = "s"
                            query = ""
                            cursor = None
                            page_size = 30 }
                  )

              Expect.isFalse
                  (Response.matches catalog (Notification.Settings("r", SettingsFixtures.defaults)))
                  "defaults cannot satisfy catalog reads"

          testCase "invalid settings edits remain visible without losing local drafts"
          <| fun () ->
              let initial = Galatea.Tui.ClientState.create "/project" "main"

              let editing, _ =
                  Galatea.Tui.ClientState.update
                      (Galatea.Tui.ClientEvent.Act(
                          Galatea.Tui.ClientAction.SetEditor("main:message", Galatea.Terminal.TextEditor("unsent"))
                      ))
                      initial

              let next, effects =
                  Galatea.Tui.ClientState.update
                      (Galatea.Tui.ClientEvent.Act(
                          Galatea.Tui.ClientAction.CreateRequest(
                              RequestOperation.Settings SettingsOperation.SetDefaults,
                              "set_defaults",
                              [ "expected_version", JsonSerializer.SerializeToElement "v"
                                "values", request """{"max_tokens":"invalid"}""" ]
                          )
                      ))
                      editing

              Expect.isEmpty effects "invalid edit never enters the transport"
              Expect.stringContains next.notice.Value "max_tokens" "the failed field is visible"
              Expect.equal next.interaction.editors["main:message"].Text "unsent" "local draft remains"

          testCase "oversized settings replies keep their request correlation"
          <| fun () ->
              let snapshot =
                  { SettingsFixtures.defaults with
                      model_choices = [ String.replicate 1_048_576 "x" ] }

              match
                  NotificationLine.encode (Notification.Settings("large-settings", snapshot))
                  |> ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes
                  |> ok
              with
              | Notification.Problem problem ->
                  Expect.equal problem.id (Some "large-settings") "bounded fallback matches the request"
              | _ -> failtest "expected bounded failure" ]

let tests = testList "client settings" [ unitTests; integrationTests ]
