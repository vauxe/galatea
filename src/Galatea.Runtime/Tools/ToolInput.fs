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

    let private field (root: JsonElement) (name: string) =
        match root.TryGetProperty name with
        | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
        | _ -> None

    let optionalString (root: JsonElement) name =
        match field root name with
        | None -> Ok None
        | Some value ->
            StrictJson.text value
            |> ofOption $"'%s{name}' must be a string."
            |> Result.map Some

    let requiredString root name =
        optionalString root name |> Result.bind (ofOption $"'%s{name}' is required.")

    let optionalInt (root: JsonElement) name minimum maximum =
        match field root name with
        | None -> Ok None
        | Some value ->
            let mutable number = 0

            if
                value.ValueKind = JsonValueKind.Number
                && value.TryGetInt32(&number)
                && number >= minimum
                && number <= maximum
            then
                Ok(Some number)
            else
                Error $"'%s{name}' must be an integer from %d{minimum} through %d{maximum}."

    let optionalBool (root: JsonElement) name =
        match field root name with
        | None -> Ok None
        | Some value when value.ValueKind = JsonValueKind.True -> Ok(Some true)
        | Some value when value.ValueKind = JsonValueKind.False -> Ok(Some false)
        | Some _ -> Error $"'%s{name}' must be a boolean."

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
            if directory.IsNone then
                Error "This Session has no workspace."
            elif Path.IsPathFullyQualified path then
                HostFilePath.resolveRealPath path
            elif Path.IsPathFullyQualified directory.Value then
                HostFilePath.fullPathFrom directory.Value path
                |> Result.bind HostFilePath.resolveRealPath
            else
                Error "The Session working directory is not an absolute path.")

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

    let outsideGitMetadata root path =
        let rec check (candidate: string) =
            if HostFilePath.samePath candidate root then
                true
            else
                match Path.GetDirectoryName candidate with
                | null -> false
                | parent ->
                    let metadata = Path.Combine(parent, ".git")

                    let outside =
                        match Galatea.UnixFileStatus.entry metadata with
                        | Some identity -> Galatea.UnixFileStatus.entry candidate <> Some identity
                        | None ->
                            not (String.Equals(Path.GetFileName candidate, ".git", StringComparison.OrdinalIgnoreCase))

                    outside && check parent

        check path

    let writable (context: ToolContext) path =
        result {
            let! path = confirm context path

            match context.settings.workspace with
            | Workspace.Worktree(wt, WorkspaceAccess.ReadWrite) ->
                let! actual = HostFilePath.resolveRealPath wt.path

                do!
                    check
                        (HostFilePath.samePath actual wt.path
                         && HostFilePath.within actual path
                         && outsideGitMetadata actual path)
                        "Managed worktree writes must stay inside the worktree and outside its Git metadata."
            | Workspace.Dir(_, WorkspaceAccess.ReadWrite) -> ()
            | _ -> return! Error "A writable workspace is required."

            return path
        }

    let scopeOf (context: ToolContext) : ToolScope =
        {
            directory = context.directory
            sessionDirectory = context.sessionDirectory
        }
