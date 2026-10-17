namespace Galatea.Protocol

open System
open System.Text.Json

/// Validate non-text workspace responses before clients consume their fields.
module WorkspaceResponse =
    let tryValidate operation (root: JsonElement) =
        try
            let require condition message =
                if not condition then
                    invalidOp message

            let objectValue (value: JsonElement) =
                require (value.ValueKind = JsonValueKind.Object) "Expected an object."
                let names = value.EnumerateObject() |> Seq.map _.Name |> Seq.toList
                require ((Set.ofList names).Count = names.Length) "Duplicate property."

            let field name (value: JsonElement) = value.GetProperty(name: string)

            let text name value =
                let item = field name value
                require (item.ValueKind = JsonValueKind.String) (name + " must be text.")
                item.GetString() |> Option.ofObj |> Option.get

            let required name value =
                let result = text name value
                require (not (String.IsNullOrWhiteSpace result)) (name + " must not be empty.")
                result

            let optionalText name value =
                if (field name value).ValueKind = JsonValueKind.Null then
                    None
                else
                    Some(text name value)

            let flag name value = (field name value).GetBoolean()

            let number name value =
                let item = field name value
                let mutable result = 0L

                require
                    (item.ValueKind = JsonValueKind.Number
                     && item.TryGetInt64(&result)
                     && result >= 0L)
                    (name + " must be a nonnegative integer.")

                result

            let array name value =
                let item = field name value
                require (item.ValueKind = JsonValueKind.Array) (name + " must be an array.")
                item.EnumerateArray() |> Seq.toList

            let page items =
                let cursor = optionalText "cursor" root |> Option.filter ((<>) "")
                require (flag "complete" root = cursor.IsNone) "Page completion disagrees with its cursor."
                require (cursor.IsNone || not (List.isEmpty items)) "Incomplete page makes no progress."
                let paths = items |> List.map (required "path")
                require ((Set.ofList paths).Count = paths.Length) "Duplicate page entry."

            objectValue root

            match operation with
            | WorkspaceOperation.List ->
                required "path" root |> ignore
                optionalText "repository" root |> ignore
                let items = array "items" root

                for item in items do
                    objectValue item
                    require (text "name" item <> "") "Directory entry name must not be empty."
                    required "path" item |> ignore
                    flag "directory" item |> ignore
                    flag "link" item |> ignore
                    let git = field "git" item

                    if git.ValueKind <> JsonValueKind.Null then
                        objectValue git

                        for name in [ "staged"; "unstaged"; "untracked"; "conflicted" ] do
                            flag name git |> ignore

                page items
            | WorkspaceOperation.GitStatus ->
                required "repository" root |> ignore
                required "source_version" root |> ignore
                let total = number "total_entries" root
                let entries = array "entries" root
                require (int64 entries.Length <= total) "Git page exceeds its total."

                for entry in entries do
                    objectValue entry
                    required "path" entry |> ignore

                    for name in [ "index"; "worktree" ] do
                        require ((text name entry).Length = 1) "Invalid Git status code."

                    flag "untracked" entry |> ignore
                    flag "conflicted" entry |> ignore
                    optionalText "renamed_from" entry |> ignore

                page entries
            | WorkspaceOperation.Search ->
                optionalText "continuation" root |> ignore

                let skipped =
                    [ "skipped_excluded"; "skipped_links"; "skipped_binary"; "skipped_oversized" ]
                    |> List.map (fun name -> number name root)

                require
                    (flag "complete" root = (skipped |> List.forall ((=) 0L)))
                    "Search completion disagrees with skipped content."

                for hit in array "hits" root do
                    objectValue hit
                    required "path" hit |> ignore
                    require (List.contains (text "kind" hit) [ "File"; "Directory"; "Text" ]) "Invalid search hit kind."

                    for name in [ "line"; "column" ] do
                        if (field name hit).ValueKind <> JsonValueKind.Null then
                            require (number name hit > 0L) "Search coordinates start at one."

                    optionalText "preview" hit |> ignore
                    flag "preview_truncated" hit |> ignore
            | WorkspaceOperation.Capture ->
                required "token" root |> ignore
                let digest = required "digest" root

                require
                    (digest.Length = 64
                     && digest
                        |> Seq.forall (fun ch -> (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                    "Invalid content digest."

                required "media_type" root |> ignore
                let length = number "byte_length" root
                let preview = optionalText "preview" root
                let unavailable = flag "preview_unavailable" root
                let truncated = flag "preview_truncated" root
                require (unavailable = preview.IsNone && not (unavailable && truncated)) "Inconsistent capture preview."
                optionalText "source_version" root |> ignore

                if flag "source_verified" root then
                    required "path" root |> ignore
                    let start = number "range_start" root
                    let ending = number "range_end" root
                    require (ending >= start && ending - start = length) "Capture range disagrees with its size."
                    require (required "source_version" root = digest) "Capture version disagrees with its digest."
                else
                    let source = field "source" root
                    objectValue source
                    let kind = required "kind" source
                    require (List.contains kind [ "diff"; "message"; "log"; "text" ]) "Invalid capture source."
                    required "id" source |> ignore

                    if kind = "diff" then
                        required "base" source |> ignore
                        required "target" source |> ignore
            | WorkspaceOperation.Mkdir ->
                required "path" root |> ignore
                flag "created" root |> ignore
            | WorkspaceOperation.Preview
            | WorkspaceOperation.GitDiff -> invalidOp "Use the workspace text decoder."

            Ok()
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? FormatException -> Error "Malformed workspace response."
