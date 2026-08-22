module Galatea.App.AgentPluginsTests

open System
open System.IO
open Expecto
open Galatea.App

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private withPluginRoot action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-plugin-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let ``plugin activation validates the manifest and reports ignored components`` () =
    withPluginRoot (fun root ->
        let plugin = Path.Combine(root, "selected")
        let skills = Path.Combine(plugin, "skills")
        Directory.CreateDirectory skills |> ignore

        File.WriteAllText(
            Path.Combine(plugin, "plugin.json"),
            """{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"portable-name","extensions":false,"future":1}"""
        )

        File.WriteAllText(Path.Combine(plugin, "mcp.json"), "{}")

        let activation = AgentPlugins.activate root [ "selected" ] |> requireOk "plugins"
        let package = activation.plugins |> List.exactlyOne

        Expect.equal package.selection "selected" "configuration selects the package directory"
        Expect.equal package.name "portable-name" "the manifest owns the portable package name"
        Expect.equal package.skillsDirectory (Some skills) "skills use the standard fixed location"
        Expect.equal activation.skillDirectories [ skills ] "supported components become skill roots"

        Expect.equal
            (activation.notices |> List.map _.subject)
            [ "plugin.json.extensions"; "plugin.json.future"; "mcp.json" ]
            "non-fatal manifest exceptions and unsupported components are visible")

let ``fatal manifest violations reject the selected plugin`` () =
    withPluginRoot (fun root ->
        let plugin = Path.Combine(root, "broken")
        Directory.CreateDirectory plugin |> ignore

        File.WriteAllText(
            Path.Combine(plugin, "plugin.json"),
            """{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"broken","author":{"handle":"unknown"}}"""
        )

        match AgentPlugins.activate root [ "broken" ] with
        | Error(AgentPluginsFailure.InvalidPlugin message) ->
            Expect.stringContains message "author.handle" "closed nested objects fail at the package boundary"
        | result -> failtestf "invalid manifest returned %A" result)

let tests =
    testList
        "Galatea.App.AgentPluginsTests"
        [ testList
              "unit"
              [ testCase
                    "plugin activation validates the manifest and reports ignored components"
                    ``plugin activation validates the manifest and reports ignored components``
                testCase
                    "fatal manifest violations reject the selected plugin"
                    ``fatal manifest violations reject the selected plugin`` ] ]
