module internal Galatea.App.DebugRequest

open System.Globalization
open System.IO
open Galatea.Protocol

let private rate value =
    value
    |> Option.map (fun (n: float) -> n.ToString("0.#%", CultureInfo.InvariantCulture))
    |> Option.defaultValue "unreported"

let private text (output: TextWriter) (preview: RequestPreviewSnapshot) =
    let head = preview.preview_at_current_head
    let id value = defaultArg value "none"

    let content (c: RedactedContent) =
        $"%s{c.redaction} %d{c.bytes} B sha256=%s{c.sha256}"

    let prefix = if head.prefix_frozen then "frozen" else "cold"

    let estimate =
        if head.anchored_to_reported then
            "anchored"
        else
            "structural"

    output.WriteLine($"Request preview at current head %s{id head.head} | Session %s{head.session}")

    output.WriteLine(
        $"Model %s{head.model} | provider %s{id head.provider} | permission %s{head.permission_mode.key} | prefix %s{prefix} | summary %s{id head.summary_boundary}"
    )

    output.WriteLine(
        $"Input %d{head.estimated_input} tokens (%s{estimate}) | reserved output %d{head.reserved_output} | window %d{head.context_window} | cutoff %s{id head.cutoff}"
    )

    output.WriteLine(
        $"Suspended tool turn {head.suspended_tool_turn.ToString().ToLowerInvariant()} | prospective compaction {head.prospective_compaction.ToString().ToLowerInvariant()}"
    )

    output.WriteLine($"Instructions %s{content head.instructions}")

    for tool in preview.tools do
        output.WriteLine(
            $"Tool %s{tool.label} (%d{tool.name_bytes} B sha256=%s{tool.name_sha256}) | description %s{content tool.description} | schema %s{content tool.schema}"
        )

    let messages label entries =
        output.WriteLine(label: string)

        for entry in entries do
            let bytes =
                entry.media_bytes
                |> Option.map string<int64>
                |> Option.defaultValue "unavailable"

            output.WriteLine(
                $"  %s{entry.message} %s{entry.role} | cleared {entry.cleared.ToString().ToLowerInvariant()} | text %d{entry.text_bytes} B | images %d{entry.image_parts}, %s{bytes} B | payload %s{content entry.payload}"
            )

    messages "Effective messages" preview.messages
    messages $"Queued inputs (%d{head.queued_count})" preview.queued
    let audit = head.cache_audit

    output.WriteLine(
        $"Cache audit | %d{audit.recorded_turns} turns, %d{audit.comparable_pairs} comparable pairs | latest hit %s{rate audit.latest_hit_rate} | overall hit %s{rate audit.overall_hit_rate}"
    )

    output.WriteLine(
        $"Read %d{audit.total_usage.cache_read} | write %d{audit.total_usage.cache_write} | estimated prior-input shortfall %d{audit.estimated_prior_input_shortfall} tokens (%d{audit.notable_shortfalls} notable)"
    )

    for turn in preview.cache_turns do
        let comparison =
            match turn.comparison with
            | CacheComparisonSnapshot.Reset reason -> $"reset %s{reason}"
            | CacheComparisonSnapshot.Comparable gap -> $"estimated shortfall %d{gap}"

        output.WriteLine(
            $"  %s{turn.message} model_sha256=%s{turn.model_sha256} | input %d{turn.usage.input}, output %d{turn.usage.output}, read %d{turn.usage.cache_read}, write %d{turn.usage.cache_write} | hit %s{rate turn.hit_rate} | %s{comparison}"
        )

    preview.notes |> List.iter output.WriteLine

let run session json (output: TextWriter) cancellation connection =
    let rec read offset pages =
        task {
            let query =
                Request.ReadHistory(
                    CliRequest.id (),
                    {
                        session = session
                        view = HistoryReadView.RequestPreview offset
                    }
                )

            match! CliRequest.send connection cancellation query with
            | Error reason -> return Error reason
            | Ok(ServerFrame.Reply(_, HostReply.History(_, HistoryReply.RequestPreview page))) ->
                match pages with
                | first :: _ when first.preview_at_current_head <> page.preview_at_current_head ->
                    return Error "Request preview changed while paging. Run the command again."
                | _ ->
                    let pages = page :: pages

                    match page.next_offset with
                    | Some next when next > offset -> return! read next pages
                    | Some _ -> return Error "Invalid request preview continuation."
                    | None ->
                        let ordered = List.rev pages

                        let preview =
                            { page with
                                offset = 0
                                tools = ordered |> List.collect _.tools
                                messages = ordered |> List.collect _.messages
                                queued = ordered |> List.collect _.queued
                                cache_turns = ordered |> List.collect _.cache_turns
                            }

                        if json then
                            output.WriteLine(
                                Galatea.App.Common.JsonCodec.encodeToString
                                    ProtocolCodecs.requestPreviewSnapshot
                                    preview
                            )
                        else
                            text output preview

                        return Ok()
            | Ok _ -> return Error "Unexpected request preview reply."
        }

    read 0 []
