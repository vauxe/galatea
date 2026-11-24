namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open ResultWorkflow

/// Reads and edits the persisted defaults. Session bindings remain controlled
/// by the existing bind operation. New Sessions read the saved defaults.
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
        let configured = [ saved.model; effective.model ] |> List.choose id

        let choices =
            [ yield! configured |> List.map _.model
              yield! project |> Option.map (snd >> _.model) |> Option.toList
              yield! configured |> List.collect (_.kind >> ModelCapabilities.modelChoices) ]
            |> List.distinct

        let reasoningChoices =
            [ "low"
              "medium"
              "high"
              yield! configured |> List.choose _.reasoningEffort
              yield! project |> Option.bind (snd >> _.reasoningEffort) |> Option.toList ]
            |> List.distinct

        { version = version
          saved = Option.map modelView saved.model
          effective = Option.map modelView effective.model
          project =
            project
            |> Option.map (fun (workdir, model) ->
                { workdir = workdir
                  model = model.model
                  reasoning_effort = model.reasoningEffort })
          model_choices = choices
          reasoning_choices = reasoningChoices
          restart_required =
            (saved.mcp <> effective.mcp
             || saved.hooks <> effective.hooks
             || saved.permissions.rules <> effective.permissions.rules) }

    let private ensureObject (parent: JsonObject) (name: string) =
        match parent[name] with
        | :? JsonObject as existing -> existing
        | _ ->
            let created = JsonObject()
            parent[name] <- created
            created

    let private withConfiguration directory body =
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

                    let! saved = Config.parse raw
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
        withConfiguration directory (fun _ _ saved previous ->
            result {

                let! project =
                    workdir
                    |> traverseOption (fun workdir ->
                        result {
                            let! model = Config.projectModel directory workdir saved.model
                            let! fullPath = HostFilePath.fullPath workdir
                            return model |> Option.map (fun configured -> fullPath, configured)
                        })

                return settingsView effective saved previous (Option.flatten project)
            })

    let setDefaults directory (effective: HostConfiguration) expectedVersion (changes: SettingEdit list) =
        withConfiguration directory (fun path raw _ previous ->
            result {

                do! check (expectedVersion = previous) "Configuration changed; refresh settings before applying."

                do! check (not changes.IsEmpty) "No settings were supplied."

                let! tree =
                    match JsonNode.Parse raw with
                    | :? JsonObject as value -> Ok value
                    | _ -> Error "Configuration must be an object."

                let edits = List.map SettingEdit.field changes
                let edited = edits |> List.map fst |> Set.ofList
                do! check (edited.Count = edits.Length) "Duplicate settings edit."

                let kind =
                    changes
                    |> List.tryPick (function
                        | SettingEdit.Kind kind -> Some kind
                        | _ -> None)

                match kind with
                | Some None ->
                    do!
                        check
                            (edits |> List.forall (fun (_, value) -> isNull value))
                            "Choose a provider kind to set model fields."

                    tree.Remove "model" |> ignore
                | _ ->
                    do! check (kind.IsSome || tree.ContainsKey "model") "Choose a provider kind first."
                    let model = ensureObject tree "model"

                    for name, value in edits do
                        if isNull value then
                            model.Remove name |> ignore
                        else
                            model[name] <- value

                    let seed name value =
                        if not (edited.Contains name || model.ContainsKey name) then
                            model[name] <- JsonValue.Create(value: string)

                    let remove name =
                        if not (edited.Contains name) then
                            model.Remove name |> ignore

                    let baseUrl =
                        model["base_url"]
                        |> Option.ofObj
                        |> Option.map (fun value -> value.GetValue<string>().TrimEnd('/'))

                    match kind with
                    | Some(Some ProviderKind.ChatGpt) ->
                        remove "key_env"

                        if baseUrl |> Option.exists ((<>) ChatGptOAuth.resource) then
                            remove "base_url"

                        seed "model" "gpt-5.4"
                    | Some(Some kind) ->
                        remove "auth_file"

                        if kind = ProviderKind.Anthropic then
                            seed "key_env" "ANTHROPIC_API_KEY"
                            seed "model" "claude-sonnet-4-6"

                            if baseUrl = Some(ProviderKinds.defaultBaseUrl ProviderKind.OpenAi) then
                                remove "base_url"
                        else
                            seed "key_env" "OPENAI_API_KEY"

                            seed
                                "model"
                                (if kind = ProviderKind.OpenAi then
                                     "gpt-5.4"
                                 else
                                     "gpt-4o-mini")

                            if baseUrl = Some(ProviderKinds.defaultBaseUrl ProviderKind.Anthropic) then
                                remove "base_url"
                    | _ -> ()

                let! parsed, encoded = replace directory path previous tree
                return settingsView effective parsed (version encoded) None
            })

    /// Appends allow rules to the user configuration's `permissions.allow` and returns the saved rules.
    /// Only this file grants authority; project configuration cannot.
    let addAllowRules directory (rules: string list) =
        withConfiguration directory (fun path raw _ previous ->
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
