namespace Galatea.App.Tools

open System
open System.IO
open System.Text.Json
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Agent

/// Strict decoding of tool arguments: one JSON object with known, unique members. All functions are pure.
module internal ToolJson =
    /// Parses any JSON object, for tools whose schema the harness does not own.
    let parseAnyObject (arguments: string) =
        StrictJson.withParsedObject "Arguments" arguments _.Clone()

    /// Parses an object, rejecting duplicate members and members outside `allowed`.
    let onlyFields (allowed: string list) (root: JsonElement) =
        result {

            match
                root.EnumerateObject()
                |> Seq.tryFind (fun property -> not (List.contains property.Name allowed))
            with
            | Some property -> return! Error $"Unknown argument '%s{property.Name}'."
            | None -> return root
        }

    let parseObject allowed arguments =
        parseAnyObject arguments |> Result.bind (onlyFields allowed)

    let private present root name =
        StrictJson.tryProperty name root
        |> Option.filter (fun value -> value.ValueKind <> JsonValueKind.Null)

    let optionalString root name =
        present root name
        |> traverseOption (fun value -> StrictJson.text value |> ofOption $"'%s{name}' must be a string.")

    let requiredString root name =
        optionalString root name |> Result.bind (ofOption $"'%s{name}' is required.")

    let optionalInt root name minimum maximum =
        present root name
        |> traverseOption (fun value ->
            match StrictJson.tryInt32 value with
            | Some number when number >= minimum && number <= maximum -> Ok number
            | _ -> Error $"'%s{name}' must be an integer from %d{minimum} through %d{maximum}.")

    let private readBool name (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.True -> Ok true
        | JsonValueKind.False -> Ok false
        | _ -> Error $"'%s{name}' must be a boolean."

    let optionalBool root name =
        present root name |> traverseOption (readBool name)

    let flag root name =
        StrictJson.tryProperty name root
        |> traverseOption (readBool name)
        |> Result.map (Option.defaultValue false)

/// Path resolution shared by permission targets and execution, so both see the same file.
module internal ToolPaths =
    /// Session storage folders the core writes: task output streams, saved results, and saved files.
    let sessionFolders = [ "tasks"; "results"; "files" ]

    let private valid (path: string) =
        if String.IsNullOrWhiteSpace path then
            Error "'path' must not be blank."
        elif path.Contains '\000' then
            Error "'path' must not contain NUL characters."
        else
            Ok path

    /// Resolves an absolute path, or a path relative to the Session working directory.
    let resolve (directory: string option) (path: string) =
        valid path
        |> Result.bind (fun path ->
            match directory with
            | None -> Error "This Session has no workspace."
            | Some _ when Path.IsPathFullyQualified path -> HostFilePath.resolveRealPath path
            | Some directory when Path.IsPathFullyQualified directory ->
                HostFilePath.fullPathFrom directory path
                |> Result.bind HostFilePath.resolveRealPath
            | Some _ -> Error "The Session working directory is not an absolute path.")

    /// The Session-directory reading of a relative `tasks/`, `results/`, or `files/` path, if it stays inside.
    let sessionCandidate (sessionDirectory: string) (path: string) =
        let segments =
            path.Split('/', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

        match segments with
        | folder :: _ :: _ when
            List.contains folder sessionFolders
            && Path.IsPathFullyQualified sessionDirectory
            ->
            let root = Path.GetFullPath sessionDirectory
            let candidate = Path.GetFullPath(Path.Combine(Array.ofList (root :: segments)))

            if Permissions.within root candidate then
                Some candidate
            else
                None
        | _ -> None

    /// Like `resolve`, but a relative Session-folder path names a Session file when `exists` reports one.
    let resolveReadable (exists: string -> bool) (scope: ToolScope) (path: string) =
        valid path
        |> Result.bind (fun path ->
            let session =
                if Path.IsPathFullyQualified path then
                    None
                else
                    sessionCandidate scope.sessionDirectory path |> Option.filter exists

            match session with
            | _ when scope.directory.IsNone -> Error "This Session has no workspace."
            | Some file -> HostFilePath.resolveRealPath file
            | None -> resolve scope.directory path)

    let confirm (context: ToolContext) path =
        match context.reviewedPath with
        | Some reviewed when not (HostFilePath.samePath reviewed path) ->
            Error "The resolved path changed after the permission decision."
        | _ -> Ok path

    let scopeOf (context: ToolContext) : ToolScope =
        {
            directory = context.directory
            workspace = context.settings.workspace
            sessionDirectory = context.sessionDirectory
        }
