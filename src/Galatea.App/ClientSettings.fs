namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open ResultWorkflow

/// Reads and edits the persisted defaults. Session bindings remain controlled
/// by the existing bind operation; a saved default takes effect after restart.
module internal ClientSettings =
    let private gate = obj ()

    let private version (bytes: byte[]) =
        bytes |> ContentDigest.compute |> ContentDigest.toText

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

    let private modelView (model: ProviderConfiguration) : ProviderSettings =
        { kind = model.kind
          model = model.model
          base_url = safeUrl model.baseUrl
          key_env = model.keyEnvironment
          auth_file = model.authFile
          context_window = model.contextWindow
          max_tokens = model.maxOutputTokens
          reasoning_effort = model.reasoningEffort }

    let private settingsView
        (effective: HostConfiguration)
        (saved: HostConfiguration)
        version
        (project: (string * ProviderConfiguration) option)
        : SettingsSnapshot =
        let choices =
            [ saved.model.model
              effective.model.model
              yield! project |> Option.map (snd >> _.model) |> Option.toList
              yield! ModelCapabilities.modelChoices saved.model.kind
              yield! ModelCapabilities.modelChoices effective.model.kind ]
            |> List.distinct

        let reasoningChoices =
            [ "low"
              "medium"
              "high"
              yield! Option.toList saved.model.reasoningEffort
              yield! Option.toList effective.model.reasoningEffort
              yield! project |> Option.bind (snd >> _.reasoningEffort) |> Option.toList ]
            |> List.distinct

        { version = version
          saved = modelView saved.model
          effective = modelView effective.model
          project =
            project
            |> Option.map (fun (workdir, model) ->
                { workdir = workdir
                  model = model.model
                  reasoning_effort = model.reasoningEffort })
          model_choices = choices
          reasoning_choices = reasoningChoices
          local =
            { saved_root = saved.localRoot
              effective_root = effective.localRoot }
          restart_required = (saved <> effective) }

    let private ensureObject (parent: JsonObject) (name: string) =
        match parent[name] with
        | :? JsonObject as existing -> existing
        | _ ->
            let created = JsonObject()
            parent[name] <- created
            created

    let private withConfiguration directory parse body =
        try
            let path = Path.Combine(directory, "config.json")

            lock gate (fun () ->
                result {
                    let bytes = BoundedIO.readDirectFile 1_048_576 "configuration" path

                    let! raw =
                        try
                            Ok(Utf8.decode bytes)
                        with :? Text.DecoderFallbackException as failure ->
                            Error failure.Message

                    let! saved = parse raw
                    return! body path raw saved (version bytes)
                })
        with
        // Reading and atomically replacing the configuration are local file operations.
        | :? IOException as failure -> Error failure.Message
        | :? InvalidDataException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    /// Validates an edited configuration and replaces the file atomically, unless it changed since `previous`.
    let private replace (directory: string) (path: string) previous (tree: JsonObject) =
        result {
            let updated = tree.ToJsonString(JsonSerializerOptions(WriteIndented = true))
            let! parsed = Config.parse updated
            let encoded = Utf8.encode updated

            do! check (encoded.Length <= 1_048_576) "Configuration exceeds 1 MiB."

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

                do! check (version latest = previous) "Configuration changed; refresh settings before applying."

                File.Move(temporary, path, true)
            finally
                if File.Exists temporary then
                    File.Delete temporary

            return parsed, encoded
        }

    let get directory (effective: HostConfiguration) workdir =
        withConfiguration directory Config.parseForSettings (fun _ _ saved previous ->
            result {

                let! project =
                    workdir
                    |> traverseOption (fun workdir ->
                        result {
                            let! model = Config.projectModel directory workdir effective.model
                            let! fullPath = HostFilePath.fullPath workdir
                            return fullPath, model
                        })

                return settingsView effective saved previous project
            })

    let setDefaults directory (effective: HostConfiguration) expectedVersion (changes: SettingEdit list) =
        withConfiguration directory Config.parseForSettings (fun path raw _ previous ->
            result {

                do! check (expectedVersion = previous) "Configuration changed; refresh settings before applying."

                do! check (not changes.IsEmpty) "No settings were supplied."

                let! tree =
                    match JsonNode.Parse raw with
                    | :? JsonObject as value -> Ok value
                    | _ -> Error "Configuration must be an object."

                let edited = HashSet<string>(StringComparer.Ordinal)

                let apply (target: JsonObject) name value =
                    if edited.Add name then
                        match value with
                        | Some value -> target[name] <- JsonSerializer.SerializeToNode value
                        | None -> target.Remove name |> ignore

                        Ok()
                    else
                        Error "Duplicate settings edit."

                let applyModel name value =
                    let missing = not (tree.ContainsKey "model")
                    let model = ensureObject tree "model"

                    if missing then
                        model["kind"] <- JsonValue.Create(ProviderKind.Stub.key)

                    apply model name value

                for edit in changes do
                    do!
                        match edit with
                        | SettingEdit.Kind value -> applyModel "kind" (value |> Option.map _.key)
                        | SettingEdit.Model value -> applyModel "model" value
                        | SettingEdit.BaseUrl value -> applyModel "base_url" value
                        | SettingEdit.KeyEnvironment value -> applyModel "key_env" value
                        | SettingEdit.AuthFile value -> applyModel "auth_file" value
                        | SettingEdit.ContextWindow value -> applyModel "context_window" value
                        | SettingEdit.MaxTokens value -> applyModel "max_tokens" value
                        | SettingEdit.ReasoningEffort value -> applyModel "reasoning_effort" value
                        | SettingEdit.LocalRoot value ->
                            apply (ensureObject (ensureObject tree "tools") "local") "root" value

                let! parsed, encoded = replace directory path previous tree
                return settingsView effective parsed (version encoded) None
            })

    /// Appends allow rules to the user configuration's `permissions.allow` and returns the saved rules.
    /// Only this file grants authority; project configuration cannot.
    let addAllowRules directory (rules: string list) =
        withConfiguration directory Config.parse (fun path raw _ previous ->
            result {
                let! tree =
                    match JsonNode.Parse raw with
                    | :? JsonObject as value -> Ok value
                    | _ -> Error "Configuration must be an object."

                let permissions = ensureObject tree "permissions"

                let allow =
                    match permissions["allow"] with
                    | :? JsonArray as existing -> existing
                    | _ ->
                        let created = JsonArray()
                        permissions["allow"] <- created
                        created

                let present =
                    allow
                    |> Seq.choose (fun node -> node |> Option.ofObj |> Option.map _.GetValue<string>())
                    |> Set.ofSeq

                for rule in rules |> List.distinct |> List.filter (present.Contains >> not) do
                    allow.Add(JsonValue.Create rule)

                let! parsed, _ = replace directory path previous tree
                return parsed.permissions.rules
            })
