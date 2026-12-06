namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module internal HostBuiltIns =
    module J = JsonOutput

    let todo arguments =
        let parseItem (item: JsonElement) =
            if item.ValueKind <> JsonValueKind.Object then
                None
            else
                let fields = item.EnumerateObject() |> Seq.truncate 3 |> List.ofSeq

                match fields with
                | [ _; _ ] ->
                    match
                        ToolArguments.text item "title",
                        ToolArguments.text item "status" |> Option.bind TodoStatus.parse
                    with
                    | Some title, Some status when
                        not (String.IsNullOrWhiteSpace title)
                        && Encoding.UTF8.GetByteCount title <= 200
                        && not (title |> Seq.exists (fun c -> Char.IsControl c || c = '\u2028' || c = '\u2029'))
                        ->
                        Some { title = title; status = status }
                    | _ -> None
                | _ -> None

        let parse (root: JsonElement) =
            match root.EnumerateObject() |> Seq.truncate 2 |> List.ofSeq with
            | [ field ] when field.NameEquals "items" && field.Value.ValueKind = JsonValueKind.Array ->
                let items = field.Value

                if items.GetArrayLength() > 12 then
                    Error "todo accepts at most 12 items."
                else
                    let parsed = items.EnumerateArray() |> Seq.choose parseItem |> List.ofSeq

                    if parsed.Length = items.GetArrayLength() then
                        Ok parsed
                    else
                        Error
                            "Each todo item requires only a nonblank single-line title of at most 200 UTF-8 bytes and a valid status."
            | _ -> Error "todo requires a single 'items' array."

        match ToolArguments.parse BuiltInTool.Todo parse arguments with
        | Ok items -> Outcome.Returned [ Part.TodoList items ]
        | Error reason -> Outcome.Failed reason

    let search
        (runtime: SessionCoordinator)
        (store: Store)
        (catalog: ToolCatalog)
        threshold
        session
        origin
        arguments
        checkCancellation
        =
        match ToolSearch.parse arguments with
        | Error reason -> Outcome.Failed reason
        | Ok criteria ->
            checkCancellation ()

            match store.Session session with
            | None -> Outcome.Cancelled
            | Some current ->
                match ToolSearch.deferred threshold (catalog.Adapters current) current.settings with
                | None -> Outcome.Denied ToolSearch.unavailable
                | Some selected ->
                    let loaded, total, missing = ToolSearch.matches checkCancellation selected criteria

                    let commit =
                        runtime.Run(fun () ->
                            checkCancellation ()

                            if
                                (store.Session session |> Option.exists (fun s -> not s.closed))
                                && store.IsOnBranch(session, origin)
                            then
                                store.ActivateTools(session, loaded |> List.map _.spec.name)
                                |> Result.map (fun activated ->
                                    if activated <> current.activatedTools then
                                        runtime.InvalidateBinding session)
                                |> Some
                            else
                                None)

                    match commit with
                    | None -> Outcome.Cancelled
                    | Some(Error reason) -> Outcome.Failed reason
                    | Some(Ok()) ->
                        let row (adapter: ToolAdapter) =
                            J.fields
                                [
                                    "already_loaded", J.boolean (current.activatedTools.Contains adapter.spec.name)
                                    "description", J.text adapter.spec.description
                                    "name", J.text adapter.spec.name
                                    "server", J.text (ToolSearch.server adapter)
                                ]

                        let result =
                            J.objectText
                                [
                                    "loaded", J.items row loaded
                                    "not_found", J.items J.text missing
                                    "total_matches", J.number (int64 total)
                                    "truncated", J.boolean (total > loaded.Length)
                                ]

                        Outcome.Returned [ Part.Text result ]
