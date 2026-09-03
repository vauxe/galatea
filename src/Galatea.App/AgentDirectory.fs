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
