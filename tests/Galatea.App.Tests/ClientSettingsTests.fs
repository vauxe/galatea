module Galatea.App.ClientSettingsTests

open System
open System.IO
open System.Text.Json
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
    match
        RequestOperation.parse "settings" (request.GetProperty("operation").GetString() |> Option.ofObj |> Option.get)
    with
    | RequestOperation.Settings operation ->
        ClientSettings.handle root effective operation (Request.payload (RequestOperation.Settings operation) request)
    | _ -> failtest "Expected a settings operation."

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-client-settings-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        Directory.Delete(root, true)

let tests =
    testList
        "client settings/integration"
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
