namespace Galatea.App.Tools

open System
open System.IO
open System.Text.Json
open Galatea.App
open Galatea.App.ResultWorkflow
open Galatea.Agent

/// Strict decoding of tool arguments: one JSON object with known, unique members. All functions are pure.
module internal ToolJson =
    let private parseDocument (arguments: string) =
        try
            use document = JsonDocument.Parse arguments
            Ok(document.RootElement.Clone())
        with :? JsonException as failure ->
            Error("Arguments must be JSON: " + failure.Message)

    let private requireObject (root: JsonElement) =
        check (root.ValueKind = JsonValueKind.Object) "Arguments must be a JSON object."
        |> Result.map (fun () -> root)

    /// Parses an object, rejecting duplicate members and members outside `allowed`.
    let parseObject (allowed: string list) (arguments: string) =
        result {
            let! root = parseDocument arguments |> Result.bind requireObject
            let names = root.EnumerateObject() |> Seq.map _.Name |> List.ofSeq

            match names |> List.countBy id |> List.tryFind (fun (_, count) -> count > 1) with
            | Some(name, _) -> return! Error $"Argument '%s{name}' occurs more than once."
            | None ->
                match names |> List.tryFind (fun name -> not (List.contains name allowed)) with
                | Some name -> return! Error $"Unknown argument '%s{name}'."
                | None -> return root
        }

    /// Parses any JSON object, for tools whose schema the harness does not own.
    let parseAnyObject (arguments: string) =
        parseDocument arguments |> Result.bind requireObject

    let private field (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
        | _ -> None

    let optionalString (root: JsonElement) name =
        match field root name with
        | None -> Ok None
        | Some value when value.ValueKind = JsonValueKind.String -> Ok(value.GetString() |> Option.ofObj)
        | Some _ -> Error $"'%s{name}' must be a string."

    let requiredString root name =
        optionalString root name |> Result.bind (ofOption $"'%s{name}' is required.")

    let optionalInt (root: JsonElement) name minimum maximum =
        match field root name with
        | None -> Ok None
        | Some value ->
            match value.ValueKind, value.TryGetInt32() with
            | JsonValueKind.Number, (true, number) when number >= minimum && number <= maximum -> Ok(Some number)
            | _ -> Error $"'%s{name}' must be an integer from %d{minimum} through %d{maximum}."

    let optionalBool (root: JsonElement) name =
        match field root name with
        | None -> Ok None
        | Some value when value.ValueKind = JsonValueKind.True -> Ok(Some true)
        | Some value when value.ValueKind = JsonValueKind.False -> Ok(Some false)
        | Some _ -> Error $"'%s{name}' must be a boolean."

/// Path resolution shared by permission targets and execution, so both see the same file.
/// Resolution is pure; whether a Session file exists is supplied by the caller.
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
    let resolve (directory: string) (path: string) =
        valid path
        |> Result.bind (fun path ->
            if Path.IsPathFullyQualified path then
                Ok(Path.GetFullPath path)
            elif Path.IsPathFullyQualified directory then
                Ok(Path.GetFullPath(path, directory))
            else
                Error "The Session working directory is not an absolute path.")

    /// The Session-directory reading of a relative `tasks/`, `results/`, or `files/` path, if it stays inside.
    let sessionCandidate (sessionDirectory: string) (path: string) =
        let segments =
            path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray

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
            | Some file -> Ok file
            | None -> resolve scope.directory path)

    let scopeOf (context: ToolContext) : ToolScope =
        { directory = context.directory
          sessionDirectory = context.sessionDirectory }
