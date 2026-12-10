namespace Galatea.App.Backend

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open YamlDotNet.Core
open YamlDotNet.RepresentationModel
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol

module internal PresetFiles =
    let guard io =
        BoundedIO.tryFile io
        |> Result.mapError (fun failure ->
            if BoundedIO.isMissing failure then
                "The requested file is unavailable."
            else
                failure.Message)
        |> Result.bind id

    let attributes (path: string) =
        try
            Some(File.GetAttributes path)
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> None

    let folder category data =
        result {
            let! root = HostFilePath.resolveRealPath data
            let path = Path.Combine(root, category)

            do!
                check
                    (attributes path
                     |> Option.forall (fun value ->
                         value.HasFlag FileAttributes.Directory
                         && not (value.HasFlag FileAttributes.ReparsePoint)))
                    "The preset directory must be a directory without links."

            return path
        }

    let directFile path =
        check
            (attributes path
             |> Option.forall (fun value ->
                 not (
                     value.HasFlag FileAttributes.Directory
                     || value.HasFlag FileAttributes.ReparsePoint
                     || value.HasFlag FileAttributes.Device
                 )))
            "The entry must be a regular file without links."

    let target category extension data (name: ProfileName) =
        result {
            let! folder = folder category data
            let path = Path.Combine(folder, name.value + extension)
            do! directFile path
            return folder, path
        }

    let delete target unavailable data (name: ProfileName) =
        guard (fun () ->
            result {
                let! _, path = target data name
                do! check (File.Exists path) unavailable
                File.Delete path
                return name.value
            })

    let names extension directory =
        if Directory.Exists directory then
            Directory.EnumerateFiles(directory, "*" + extension)
            |> Seq.choose (fun path ->
                let name = Path.GetFileNameWithoutExtension path

                if
                    Result.isOk (RequestChecks.profileName "$.name" name)
                    && Result.isOk (directFile path)
                then
                    Some name
                else
                    None)

        else
            Seq.empty

    let write folder path content =
        result {
            Directory.CreateDirectory folder |> ignore
            let temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp")

            try
                do
                    let options =
                        FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None)

                    options.UnixCreateMode <- UnixFileMode.UserRead ||| UnixFileMode.UserWrite

                    use output = new FileStream(temporary, options)

                    output.Write(Encoding.UTF8.GetBytes(content: string))
                    output.Flush(true)

                do! directFile path
                File.Move(temporary, path, overwrite = true)
                return ()
            finally
                File.Delete temporary
        }

module internal Profiles =
    let private maximumBytes = 81_920
    let private maximumProfiles = 256
    let private encoding = UTF8Encoding(false, true)

    let private frontmatter =
        Regex(
            "\\A---[ \\t]*\\r?\\n(?<yaml>[\\s\\S]*?)^---[ \\t]*(?:\\r?\\n|\\z)",
            RegexOptions.Multiline ||| RegexOptions.CultureInvariant
        )

    let private fields =
        set
            [
                "name"
                "display_name"
                "provider"
                "model"
                "reasoning_effort"
                "permission_mode"
                "tools"
                "raw_prompt"
            ]

    let private scalar key (node: YamlNode) =
        match node with
        | :? YamlScalarNode as value -> value.Value |> Option.ofObj |> ofOption ("Profile " + key + " must be text.")
        | _ -> Error("Profile " + key + " must be a scalar.")

    let private mapping (text: string) =
        try
            let stream = YamlStream()
            use reader = new StringReader(text)
            stream.Load reader

            match List.ofSeq stream.Documents with
            | [ document ] ->
                match document.RootNode with
                | :? YamlMappingNode as root ->
                    root.Children
                    |> Seq.map (fun entry ->
                        result {
                            let! key = scalar "field" entry.Key
                            do! check (fields.Contains key) ("Unknown profile field: " + key)
                            return key, entry.Value
                        })
                    |> Seq.toList
                    |> traverse id
                    |> Result.bind (fun entries ->
                        let fields = Map.ofList entries

                        check (entries.Length = fields.Count) "Duplicate profile field."
                        |> Result.map (fun () -> fields))
                | _ -> Error "Profile frontmatter must be a mapping."
            | _ -> Error "Profile frontmatter must contain one YAML document."
        with :? YamlException as failure ->
            Error("Invalid profile frontmatter: " + failure.Message)

    let private parseRaw =
        function
        | "true" -> Ok true
        | "false" -> Ok false
        | _ -> Error "Profile raw_prompt must be true or false."

    let parse expected (text: string) =
        result {
            do!
                check
                    (RequestChecks.utf8Length text
                     |> Option.exists (fun length -> length <= maximumBytes))
                    "Profile must be valid UTF-8 and at most 80 KiB."

            let header = frontmatter.Match text
            do! check header.Success "Profile must start with YAML frontmatter delimited by ---."
            let! fields = mapping header.Groups["yaml"].Value

            let optional key read =
                traverseOption read (Map.tryFind key fields)

            let field key = optional key (scalar key)
            let! name = field "name" |> Result.bind (ofOption "Profile name is required.")
            do! check (name = expected) "Profile name must match its filename."
            let! display = field "display_name"
            let! provider = field "provider"
            let! model = field "model"
            let! effort = field "reasoning_effort"

            let! mode =
                optional "permission_mode" (fun node ->
                    scalar "permission_mode" node
                    |> Result.bind (
                        SessionPermissionMode.tryOfKey
                        >> ofOption "Profile permission_mode must be auto, ask, plan, or bypass."
                    ))

            let! raw =
                optional "raw_prompt" (fun node -> scalar "raw_prompt" node |> Result.bind parseRaw)

            let! tools =
                optional "tools" (function
                    | :? YamlSequenceNode as sequence ->
                        sequence.Children |> List.ofSeq |> traverse (scalar "tools entry")
                    | _ -> Error "Profile tools must be a sequence.")

            return!
                CollaborationChecks.profile
                    {
                        name = name
                        display_name = display
                        provider = provider
                        model = model
                        reasoning_effort = effort
                        permission_mode = mode
                        tools = tools
                        raw_prompt = raw
                        system_prompt = text.Substring(header.Length)
                    }
        }

    let private serialize (profile: Profile) =
        let optional codec field value =
            value
            |> Option.map (fun value -> field + ": " + JsonCodec.encodeToString codec value)
            |> Option.toList

        [
            yield "---"
            yield "name: " + JsonCodec.encodeToString JsonCodec.string profile.name
            yield! optional JsonCodec.string "display_name" profile.display_name
            yield! optional JsonCodec.string "provider" profile.provider
            yield! optional JsonCodec.string "model" profile.model
            yield! optional JsonCodec.string "reasoning_effort" profile.reasoning_effort
            yield! optional JsonCodec.string "permission_mode" (profile.permission_mode |> Option.map _.key)
            yield! optional (JsonCodec.list JsonCodec.string) "tools" profile.tools
            yield! optional JsonCodec.bool "raw_prompt" profile.raw_prompt
            yield "---"
            yield profile.system_prompt
        ]
        |> String.concat "\n"

    let private folder = PresetFiles.folder "profiles"
    let private target = PresetFiles.target "profiles" ".md"

    let private names dir =
        PresetFiles.names ".md" dir
        |> Seq.truncate (maximumProfiles + 1)
        |> Seq.sort
        |> Seq.toList

    let list data =
        PresetFiles.guard (fun () ->
            result {
                let! folder = folder data
                let names = names folder
                do! check (names.Length <= maximumProfiles) "There are more than 256 profiles."
                return names
            })

    let getNamed data (name: ProfileName) =
        PresetFiles.guard (fun () ->
            result {
                let! _, path = target data name
                do! check (File.Exists path) "Profile is unavailable."
                let bytes = BoundedIO.readDirectFile maximumBytes "profile" path
                return! parse name.value (encoding.GetString bytes)
            })

    let get data name =
        ProfileName.tryCreate name |> Result.bind (getNamed data)

    let save data profile =
        PresetFiles.guard (fun () ->
            result {
                let! profile = CollaborationChecks.profile profile
                let! name = ProfileName.tryCreate profile.name
                let! folder, path = target data name
                let content = serialize profile
                let! _ = parse profile.name content

                if not (File.Exists path) then
                    do! check ((names folder).Length < maximumProfiles) "There are already 256 profiles."

                do! PresetFiles.write folder path content
                return profile
            })

    let delete data name =
        PresetFiles.delete target "Profile is unavailable." data name
