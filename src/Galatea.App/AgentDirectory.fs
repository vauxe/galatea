namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open Galatea.Core

[<RequireQualifiedAccess>]
type AgentDirectoryFailure =
    | InvalidPath
    | MissingDirectory
    | MissingConfig
    | MissingSeed
    | InvalidConfig of message: string
    | InvalidSeed of message: string
    | StorageFailure of message: string

type AgentDirectoryError =
    { path: string
      reason: AgentDirectoryFailure }

type AgentDirectory = private AgentDirectory of string

type AgentConfig =
    private
        { sourceValue: string
          textValue: ExactText
          jsonValue: JsonElement }

module AgentConfig =
    let source config = config.sourceValue
    let text config = config.textValue
    let json config = config.jsonValue

module AgentDirectory =

    [<Literal>]
    let private maximumConfigBytes = 1024 * 1024

    let private error path reason = Error { path = path; reason = reason }

    let path (AgentDirectory value) = value

    let configPath directory =
        Path.Combine(path directory, "config.json")

    let seedPath directory = Path.Combine(path directory, "seed.md")
    let storeDirectory directory = Path.Combine(path directory, "store")
    let skillsDirectory directory = Path.Combine(path directory, "skills")
    let pluginsDirectory directory = Path.Combine(path directory, "plugins")

    let select (value: string | null) =
        match Option.ofObj value with
        | None -> error "" AgentDirectoryFailure.InvalidPath
        | Some value when String.IsNullOrWhiteSpace value -> error value AgentDirectoryFailure.InvalidPath
        | Some value ->
            try
                let normalized = Path.GetFullPath value

                if Directory.Exists normalized then
                    Ok(AgentDirectory normalized)
                else
                    error normalized AgentDirectoryFailure.MissingDirectory
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> error value AgentDirectoryFailure.InvalidPath

    let internal resolveDefaultPath (isWindows: bool) (isMacOS: bool) home localData (xdgData: string option) =
        let resolved =
            if isWindows then
                Path.Combine(localData, "Galatea")
            elif isMacOS then
                Path.Combine(home, "Library", "Application Support", "Galatea")
            else
                let root =
                    match xdgData with
                    | Some value when Path.IsPathFullyQualified value -> value
                    | _ -> Path.Combine(home, ".local", "share")

                Path.Combine(root, "galatea")

        if not (Path.IsPathFullyQualified resolved) then
            invalidOp "The operating system did not provide an absolute application data directory."

        resolved

    let defaultPath () =
        resolveDefaultPath
            (OperatingSystem.IsWindows())
            (OperatingSystem.IsMacOS())
            (Environment.GetFolderPath Environment.SpecialFolder.UserProfile)
            (Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData)
            (Environment.GetEnvironmentVariable "XDG_DATA_HOME" |> Option.ofObj)

    let initialize path =
        if OperatingSystem.IsWindows() then
            Directory.CreateDirectory path |> ignore
        else
            Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )
            |> ignore

        let install name resource =
            let target = Path.Combine(path, name)

            if not (File.Exists target) then
                let temporary = Path.Combine(path, "." + name + "." + Guid.NewGuid().ToString("N"))

                try
                    do
                        use source =
                            typeof<AgentDirectory>.Assembly.GetManifestResourceStream resource
                            |> Option.ofObj
                            |> Option.defaultWith (fun () -> invalidOp ("Missing bundled resource: " + resource))

                        use output =
                            new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                        source.CopyTo output
                        output.Flush true

                    try
                        File.Move(temporary, target)
                    with :? IOException when File.Exists target ->
                        ()
                finally
                    if File.Exists temporary then
                        File.Delete temporary

        // Missing configuration for an existing store is an error, not permission
        // to replace its provider or authority settings with defaults.
        if not (File.Exists(Path.Combine(path, "store", "agent.sqlite"))) then
            install "config.json" "Galatea.default-config.json"
            install "seed.md" "Galatea.seed.md"

    let private validateUniqueProperties root =
        let rec validate path (value: JsonElement) =
            match value.ValueKind with
            | JsonValueKind.Object ->
                let names = HashSet<string>(StringComparer.Ordinal)

                for property in value.EnumerateObject() do
                    if not (names.Add property.Name) then
                        raise (FormatException(sprintf "duplicate configuration field '%s.%s'" path property.Name))

                    validate (path + "." + property.Name) property.Value
            | JsonValueKind.Array ->
                value.EnumerateArray()
                |> Seq.iteri (fun index item -> validate (sprintf "%s[%d]" path index) item)
            | _ -> ()

        validate "$" root

    let loadConfig directory =
        let source = configPath directory

        if not (File.Exists source) then
            error source AgentDirectoryFailure.MissingConfig
        else
            try
                let bytes = BoundedIO.readDirectFile maximumConfigBytes "agent config" source
                let strictUtf8 = UTF8Encoding(false, true)
                let raw = strictUtf8.GetString bytes

                let text =
                    ExactText.tryCreate (int64 maximumConfigBytes) raw
                    |> Result.defaultWith (fun failure ->
                        raise (FormatException(sprintf "invalid configuration text: %A" failure)))

                let options =
                    JsonDocumentOptions(
                        AllowTrailingCommas = false,
                        CommentHandling = JsonCommentHandling.Disallow,
                        MaxDepth = 64
                    )

                use document = JsonDocument.Parse(bytes, options)
                let root = document.RootElement

                if root.ValueKind <> JsonValueKind.Object then
                    raise (FormatException "agent config must be a JSON object")

                validateUniqueProperties root

                Ok
                    { sourceValue = source
                      textValue = text
                      jsonValue = root.Clone() }
            with
            | :? DecoderFallbackException as failure ->
                error source (AgentDirectoryFailure.InvalidConfig failure.Message)
            | :? JsonException as failure -> error source (AgentDirectoryFailure.InvalidConfig failure.Message)
            | :? FormatException as failure -> error source (AgentDirectoryFailure.InvalidConfig failure.Message)
            | :? InvalidDataException as failure -> error source (AgentDirectoryFailure.InvalidConfig failure.Message)
            | :? NotSupportedException as failure -> error source (AgentDirectoryFailure.StorageFailure failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error source (AgentDirectoryFailure.StorageFailure failure.Message)
            | :? IOException as failure -> error source (AgentDirectoryFailure.StorageFailure failure.Message)

    let loadSeed maximumSeedBytes directory =
        let source = seedPath directory

        if not (File.Exists source) then
            error source AgentDirectoryFailure.MissingSeed
        elif maximumSeedBytes <= 0 then
            error source (AgentDirectoryFailure.InvalidSeed "the seed byte limit must be positive")
        else
            try
                let bytes = BoundedIO.readDirectFile maximumSeedBytes "agent seed" source
                let raw = UTF8Encoding(false, true).GetString bytes

                ExactText.tryCreate (int64 maximumSeedBytes) raw
                |> Result.mapError (fun failure ->
                    { path = source
                      reason = AgentDirectoryFailure.InvalidSeed(sprintf "%A" failure) })
            with
            | :? DecoderFallbackException as failure -> error source (AgentDirectoryFailure.InvalidSeed failure.Message)
            | :? InvalidDataException as failure -> error source (AgentDirectoryFailure.InvalidSeed failure.Message)
            | :? NotSupportedException as failure -> error source (AgentDirectoryFailure.StorageFailure failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error source (AgentDirectoryFailure.StorageFailure failure.Message)
            | :? IOException as failure -> error source (AgentDirectoryFailure.StorageFailure failure.Message)
