namespace Galatea.App

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Protocol

/// Reads and edits the persisted defaults. Session bindings remain controlled
/// by the existing bind operation; a saved default takes effect after restart.
module internal ClientSettings =
    let private gate = obj ()
    let private result value = JsonSerializer.SerializeToElement value

    let private optional (name: string) (request: JsonElement) =
        match request.TryGetProperty name with
        | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
        | _ -> None

    let private text name request =
        optional name request
        |> Option.bind (fun value -> value.GetString() |> Option.ofObj)
        |> Option.defaultValue ""

    let private version (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexString |> _.ToLowerInvariant()

    let private safeUrl (raw: string) =
        try
            let builder = UriBuilder raw

            if builder.UserName <> "" || builder.Password <> "" then
                builder.UserName <- ""
                builder.Password <- ""
                builder.Uri.AbsoluteUri
            else
                raw
        with :? UriFormatException ->
            raw

    let private modelView (model: ProviderConfiguration) =
        {| kind = ProviderKind.name model.kind
           model = model.model
           base_url = safeUrl model.baseUrl
           key_env = model.keyEnvironment
           auth_file = model.authFile
           context_window = model.contextWindow
           max_tokens = model.maxOutputTokens
           reasoning_effort = model.reasoningEffort |}

    let private settingsView
        (effective: HostConfiguration)
        (saved: HostConfiguration)
        version
        (project: (string * ProviderConfiguration) option)
        =
        let choices =
            [ yield saved.model.model
              yield effective.model.model
              yield! project |> Option.map (snd >> _.model) |> Option.toList
              for preset in saved.presets.Values do
                  match preset.model with
                  | Some model -> yield model
                  | None -> () ]
            |> List.distinct

        let reasoningChoices =
            [ yield! Option.toList saved.model.reasoningEffort
              yield! Option.toList effective.model.reasoningEffort
              yield! project |> Option.bind (snd >> _.reasoningEffort) |> Option.toList
              for preset in saved.presets.Values do
                  yield! Option.toList preset.reasoningEffort ]
            |> List.distinct

        result
            {| version = version
               saved = modelView saved.model
               effective = modelView effective.model
               project =
                project
                |> Option.map (fun (workdir, model) ->
                    {| workdir = workdir
                       model = model.model
                       reasoning_effort = model.reasoningEffort |})
               model_choices = choices
               reasoning_choices = reasoningChoices
               reasoning_free_text = true
               local =
                {| saved_enabled = saved.localEnabled
                   saved_root = saved.localRoot
                   effective_enabled = effective.localEnabled
                   effective_root = effective.localRoot |}
               restart_required = (saved <> effective) |}

    let handle directory (effective: HostConfiguration) (operation: SettingsOperation) (request: JsonElement) =
        try
            if request.ValueKind <> JsonValueKind.Object then
                invalidOp "Settings request must be an object."

            let path = Path.Combine(directory, "config.json")

            lock gate (fun () ->
                let bytes = BoundedIO.readDirectFile 1_048_576 "configuration" path
                let raw = Utf8.decode bytes
                let saved = Config.parse raw |> Result.defaultWith invalidOp
                let previous = version bytes

                match operation with
                | SettingsOperation.Get ->
                    let project =
                        optional "workdir" request
                        |> Option.map (fun value ->
                            let workdir = value.GetString() |> Option.ofObj |> Option.defaultValue ""

                            let model =
                                Config.projectModel directory workdir effective.model
                                |> Result.defaultWith invalidOp

                            Path.GetFullPath workdir, model)

                    Ok(settingsView effective saved previous project)
                | SettingsOperation.SetDefaults ->
                    if text "expected_version" request <> previous then
                        invalidOp "Configuration changed; refresh settings before applying."

                    let values = request.GetProperty "values"

                    if values.ValueKind <> JsonValueKind.Object then
                        invalidOp "Settings values must be an object."

                    let edits =
                        values.EnumerateObject()
                        |> Seq.map (fun item -> item.Name, item.Value)
                        |> Seq.toList

                    if edits.IsEmpty then
                        invalidOp "No settings were supplied."

                    let tree =
                        match JsonNode.Parse raw with
                        | :? JsonObject as value -> value
                        | _ -> invalidOp "Configuration must be an object."

                    for field, value in edits do
                        if
                            not (
                                List.contains
                                    field
                                    [ "kind"
                                      "model"
                                      "key_env"
                                      "auth_file"
                                      "base_url"
                                      "context_window"
                                      "max_tokens"
                                      "reasoning_effort"
                                      "local.enabled"
                                      "local.root" ]
                            )
                        then
                            invalidOp "This setting cannot be edited here."

                        let target, name =
                            if field.StartsWith("local.", StringComparison.Ordinal) then
                                let tools =
                                    match tree["tools"] with
                                    | :? JsonObject as existing -> existing
                                    | _ ->
                                        let created = JsonObject() in
                                        tree["tools"] <- created
                                        created

                                let local =
                                    match tools["local"] with
                                    | :? JsonObject as existing -> existing
                                    | _ ->
                                        let created = JsonObject() in
                                        tools["local"] <- created
                                        created

                                local, field.Substring(6)
                            else
                                let model =
                                    match tree["model"] with
                                    | :? JsonObject as existing -> existing
                                    | _ -> invalidOp "Model configuration must be an object."

                                model, field

                        if value.ValueKind = JsonValueKind.Null then
                            target.Remove name |> ignore
                        else
                            target[name] <- JsonNode.Parse(value.GetRawText())

                    let updated = tree.ToJsonString(JsonSerializerOptions(WriteIndented = true))
                    let parsed = Config.parse updated |> Result.defaultWith invalidOp
                    let encoded = Utf8.encode updated

                    if encoded.Length > 1_048_576 then
                        invalidOp "Configuration exceeds 1 MiB."

                    let temporary =
                        Path.Combine(directory, ".config-" + Guid.NewGuid().ToString("N") + ".tmp")

                    try
                        do
                            use output =
                                new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                            output.Write encoded
                            output.Flush(true)

                        if not (OperatingSystem.IsWindows()) then
                            File.SetUnixFileMode(temporary, File.GetUnixFileMode path)

                        let latest = BoundedIO.readDirectFile 1_048_576 "configuration" path

                        if version latest <> previous then
                            invalidOp "Configuration changed; refresh settings before applying."

                        File.Move(temporary, path, true)
                    finally
                        if File.Exists temporary then
                            File.Delete temporary

                    Ok(settingsView effective parsed (version encoded) None)
                | SettingsOperation.Capabilities -> invalidOp "Capabilities use the catalog handler.")
        with failure ->
            Error failure.Message
