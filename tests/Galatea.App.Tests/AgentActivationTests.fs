module Galatea.App.AgentActivationTests

open System
open System.IO
open Expecto
open Galatea.App
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let ``activation freezes configuration and selected package identity`` () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-activation-test-" + Guid.NewGuid().ToString("N"))

    let plugin = Path.Combine(root, "plugins", "research")
    Directory.CreateDirectory plugin |> ignore
    File.WriteAllText(Path.Combine(root, "config.json"), """{"model":{"kind":"stub"},"plugins":["research"]}""")

    File.WriteAllText(
        Path.Combine(plugin, "plugin.json"),
        """{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"research"}"""
    )

    try
        let activated = AgentActivation.activate root |> requireOk "activation"
        let before = AgentActivation.plugins activated |> _.plugins |> List.exactlyOne
        File.AppendAllText(Path.Combine(plugin, "plugin.json"), " ")
        let after = AgentActivation.plugins activated |> _.plugins |> List.exactlyOne

        Expect.equal (AgentActivation.configuration activated).plugins [ "research" ] "configuration is parsed once"
        Expect.equal after.manifestDigest before.manifestDigest "the activation owns the selected manifest identity"
        Expect.equal (AgentActivation.directory activated |> AgentDirectory.path) root "the directory is normalized"
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let tests =
    testList
        "Galatea.App.AgentActivationTests"
        [ testList
              "unit"
              [ testCase
                    "activation freezes configuration and selected package identity"
                    ``activation freezes configuration and selected package identity`` ] ]
