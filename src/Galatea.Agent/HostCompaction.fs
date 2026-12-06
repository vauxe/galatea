namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type internal HostCompactionPorts =
    {
        store: Store
        config: HostConfig
        runtime: HostRuntime
        catalog: ToolCatalog
        append: SessionId -> MessageBody -> StoredMessage option
        clearContext: SessionId -> unit
        offeredTools: Map<string, ToolAdapter> -> Session -> ToolSpec list
        renderPrefix: Session -> ToolSpec list -> string option -> string
        isOpen: SessionId -> bool
    }

module internal HostCompaction =
    let compact
        (ports: HostCompactionPorts)
        (current: Session)
        focus
        prefixRequest
        (summaryInput: Message list)
        plan
        (cancellation: CancellationToken)
        =
        task {
            let fullPath = ports.store.Path current.id

            let charge invoke =
                ports.runtime.ChargeTurn(ports.store, current.id, cancellation, invoke)

            match!
                HostModel.summarize charge ports.config current focus prefixRequest summaryInput plan cancellation
            with
            | Ok text ->
                cancellation.ThrowIfCancellationRequested()
                let trailing = Loop.trailingInputs fullPath

                let files =
                    HostTools.recentPaths
                        (ports.catalog.Adapters current)
                        current.settings.directory
                        (ports.store.SessionDirectory current.id)
                        fullPath

                let summary =
                    let recent =
                        if files.IsEmpty then
                            ""
                        else
                            "\n\nRecently referenced files:\n"
                            + (files |> List.map (fun p -> "- " + p) |> String.concat "\n")

                    text + recent


                let parent =
                    match trailing with
                    | first :: _ -> first.parent
                    | [] -> (List.last fullPath).id |> Some

                let tools = ports.offeredTools (ports.catalog.Adapters current) current

                let capacity =
                    Context.summaryCapacity
                        (ports.config.contextWindow current.settings)
                        (ports.config.reservedOutput current.settings)
                        (ports.renderPrefix current tools None)
                        tools
                        fullPath.Head
                        trailing

                let readPage head =
                    ports.store.RecentBranch(current.id, head, 256)

                match
                    SummaryRetention.compose
                        ports.config.retainedResult
                        ports.config.retentionHeading
                        readPage
                        parent
                        summary
                        (ports.store.TodosAt parent)
                        capacity
                        cancellation
                with
                | Error reason ->
                    ports.append current.id (MessageBody.Notice("Compaction failed: " + reason))
                    |> ignore

                    return false
                | Ok summary ->
                    let appended =
                        ports.runtime.Run(fun () ->
                            if ports.isOpen current.id then
                                cancellation.ThrowIfCancellationRequested()

                                let appended =
                                    ports.store.AppendSummary(
                                        current.id,
                                        parent,
                                        summary,
                                        trailing,
                                        ports.config.clock ()
                                    )

                                if not appended.IsEmpty then
                                    ports.clearContext current.id

                                appended
                            else
                                [])

                    for message in appended do
                        ports.config.publish (Event.MessageAppended message)

                    return not appended.IsEmpty
            | Error error ->
                ports.append current.id (MessageBody.Notice("Compaction failed: " + error))
                |> ignore

                return false
        }
