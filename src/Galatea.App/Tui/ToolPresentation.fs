namespace Galatea.Tui

open Galatea.Protocol

open System
open System.Text
open System.Text.Encodings.Web
open System.Text.Json

/// Explicitly projected tool material for a secondary details view.
/// Records remain raw so callers can preserve source identity and completeness.
type ToolDetailsProjection =
    { arguments: string option
      records: ClientItem list }

/// Presentation only. The original Call content remains available to the caller.
module ToolPresentation =
    let private num name value =
        ClientJson.field name value
        |> Option.bind (fun item ->
            let mutable number = 0L

            if item.ValueKind = JsonValueKind.Number && item.TryGetInt64(&number) then
                Some number
            else
                None)

    let private hideDuplicateReadReference (item: ClientItem) =
        match item.parts with
        | metadataPart :: referencePart :: _ when
            metadataPart.kind = ContentPartKind.Text
            && referencePart.kind = ContentPartKind.Reference
            && (metadataPart.digest |> Option.defaultValue "") = ""
            && (referencePart.digest |> Option.defaultValue "") <> ""
            && item.availability <> Some ContentAvailability.Chunked
            && item.availability <> Some ContentAvailability.Provisional
            && item.availability <> Some ContentAvailability.Unavailable
            ->
            match metadataPart.text with
            | Some raw ->
                try
                    let displayed = item.fullText.TryFind(RecordField.Part 0) |> Option.defaultValue raw

                    use document = JsonDocument.Parse displayed
                    let metadata = document.RootElement

                    match ClientJson.field "text" metadata, num "byte_length" metadata, referencePart.byte_length with
                    | Some content, Some length, Some referenceLength when
                        content.ValueKind = JsonValueKind.String
                        && length >= 0L
                        && length = referenceLength
                        && length = int64 (Encoding.UTF8.GetByteCount(content.GetString() |> nonNull))
                        && ClientJson.text "digest" metadata = (referencePart.digest |> Option.defaultValue "")
                        && (ClientJson.field "available" metadata
                            |> Option.exists (fun value -> value.ValueKind = JsonValueKind.True))
                        && (ClientJson.field "text_truncated" metadata
                            |> Option.exists (fun value -> value.ValueKind = JsonValueKind.False))
                        ->
                        true
                    | _ -> false
                with :? JsonException ->
                    false
            | _ -> false
        | _ -> false

    /// Reading order follows the recorded part order. Equal text in two parts is
    /// still two pieces of content, and loaded text replaces only its own preview.
    let private readablePartsWith hideReadReference (renderText: int -> string -> string) (item: ClientItem) =
        item.parts
        |> List.mapi (fun index part ->
            let kind = part.kind

            let preview =
                item.fullText.TryFind(RecordField.Part index)
                |> Option.defaultValue (
                    let exact = part.text |> Option.defaultValue ""

                    if exact <> "" then
                        exact
                    else
                        (part.preview |> Option.defaultValue "")
                )

            if index = 1 && hideReadReference then
                ""
            elif kind = ContentPartKind.Text then
                if preview <> "" then
                    renderText index preview
                elif (part.digest |> Option.defaultValue "") <> "" then
                    "Text attachment · View full content"
                else
                    ""
            else
                let media = part.media_type |> Option.defaultValue ""

                let name =
                    if media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) then
                        "Text attachment"
                    else
                        "Attachment"

                let loaded = item.contentSlices.TryFind index

                let description =
                    match loaded with
                    | Some slice when
                        media.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                        && slice.text.IsSome
                        ->
                        slice.text.Value
                    | Some _ -> "Preview unavailable for this media type"
                    | None when (part.preview |> Option.defaultValue "") <> "" ->
                        (part.preview |> Option.defaultValue "")
                    | None -> "View full content"

                name + " · " + description)
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat "\n\n"

    let readableParts (renderText: int -> string -> string) (item: ClientItem) = readablePartsWith false renderText item

    /// An open result retains its bytes separately from the inline JSON text.
    /// Hide that reference only when the JSON proves the returned bytes are already shown.
    let readableToolParts tool (renderText: int -> string -> string) (item: ClientItem) =
        readablePartsWith (tool = "open" && hideDuplicateReadReference item) renderText item

    let private jsonOptions =
        JsonSerializerOptions(WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    let private field (name: string) (value: JsonElement) =
        let mutable found = Unchecked.defaultof<JsonElement>

        if value.ValueKind = JsonValueKind.Object && value.TryGetProperty(name, &found) then
            Some found
        else
            None

    let private str name value =
        field name value
        |> Option.bind (fun item ->
            if item.ValueKind = JsonValueKind.String then
                item.GetString() |> Option.ofObj
            else
                None)

    let private flag name value =
        field name value
        |> Option.bind (fun item ->
            match item.ValueKind with
            | JsonValueKind.True -> Some true
            | JsonValueKind.False -> Some false
            | _ -> None)

    let private items name value =
        field name value
        |> Option.filter (fun item -> item.ValueKind = JsonValueKind.Array)
        |> Option.map (fun item -> item.EnumerateArray() |> Seq.toList)

    let private pretty (value: JsonElement) =
        JsonSerializer.Serialize(value, jsonOptions)

    let private marker minimum (value: string) =
        let mutable longest = 0
        let mutable run = 0

        for character in value do
            if character = '`' then
                run <- run + 1
                longest <- max longest run
            else
                run <- 0

        String.replicate (max minimum (longest + 1)) "`"

    let private inlineCode (value: string) =
        let value =
            if value.Contains('\n') || value.Contains('\r') then
                JsonSerializer.Serialize(value, jsonOptions)
            else
                value

        let delimiter = marker 1 value

        let padding =
            value.Length > 0
            && (value[0] = '`'
                || value[0] = ' '
                || value[value.Length - 1] = '`'
                || value[value.Length - 1] = ' ')

        delimiter
        + (if padding then " " else "")
        + value
        + (if padding then " " else "")
        + delimiter

    /// Fence a literal text part, including Markdown-looking or JSON-looking command output.
    let literal (value: string) =
        let delimiter = marker 3 value

        delimiter
        + "text\n"
        + value
        + (if value.EndsWith('\n') then "" else "\n")
        + delimiter

    let private line (builder: StringBuilder) (value: string) = builder.AppendLine value |> ignore
    let private body builder value = line builder (literal value)

    let private labelled (builder: StringBuilder) (label: string) (value: string) =
        if value.Contains('\n') || value.Contains('\r') then
            line builder (label + ":")
            body builder value
        else
            line builder (label + ": " + inlineCode value)

    let private optionalLabel builder label name value =
        str name value |> Option.iter (labelled builder label)

    let private extras (builder: StringBuilder) (value: JsonElement) (known: string list) =
        let additional =
            value.EnumerateObject()
            |> Seq.filter (fun property -> not (List.contains property.Name known))
            |> Seq.map (fun property ->
                JsonSerializer.Serialize(property.Name, jsonOptions)
                + ":"
                + property.Value.GetRawText())
            |> Seq.toList

        if not additional.IsEmpty then
            line builder "Other fields:"
            use document = JsonDocument.Parse("{" + String.concat "," additional + "}")
            body builder (pretty document.RootElement)

    let private appendOpen (builder: StringBuilder) (value: JsonElement) =
        match num "offset" value, num "end_offset" value, num "file_byte_length" value with
        | Some start, Some ending, Some total ->
            line builder (sprintf "Read bytes %d–%d of %d." start ending total)

            if ending < total then
                line builder "More file bytes remain after this range."
        | _ -> line builder "Read result."

        if flag "text_truncated" value = Some true then
            line builder "Text preview is truncated."

        if flag "available" value = Some false then
            line builder "Returned content could not be retained."

        optionalLabel builder "Problem" "problem" value

        match field "text" value with
        | Some text when text.ValueKind = JsonValueKind.String ->
            line builder "Text:"
            body builder (text.GetString() |> nonNull)
        | Some text when text.ValueKind = JsonValueKind.Null ->
            line builder "Text preview unavailable; the returned bytes were not decoded as UTF-8."
        | Some text ->
            line builder "Text field:"
            body builder (pretty text)
        | None -> ()

        extras
            builder
            value
            [ "offset"
              "end_offset"
              "file_byte_length"
              "byte_length"
              "media_type"
              "digest"
              "text"
              "text_truncated"
              "available"
              "problem" ]

    let private appendSearch (builder: StringBuilder) (value: JsonElement) =
        let hits = items "hits" value |> Option.defaultValue []
        line builder (sprintf "%d %s." hits.Length (if hits.Length = 1 then "match" else "matches"))

        if flag "complete" value = Some false then
            line builder "Scan incomplete."

        if str "continuation" value |> Option.isSome then
            line builder "More matches are available."

        match field "skipped" value with
        | Some skipped when skipped.ValueKind = JsonValueKind.Object ->
            for name, label in
                [ "excluded", "excluded entries"
                  "links", "links"
                  "binary", "binary files"
                  "oversized", "oversized files" ] do
                match num name skipped with
                | Some count when count > 0L -> line builder (sprintf "Skipped %d %s." count label)
                | _ -> ()

            extras builder skipped [ "excluded"; "links"; "binary"; "oversized" ]
        | Some skipped ->
            line builder "Skipped entries:"
            body builder (pretty skipped)
        | None -> ()

        for hit in hits do
            if hit.ValueKind = JsonValueKind.Object then
                let path = str "path" hit |> Option.defaultValue "(path unavailable)"

                let position =
                    match num "line" hit, num "byte_column" hit with
                    | Some number, Some column -> sprintf ":%d:%d" number column
                    | Some number, None -> sprintf ":%d" number
                    | _ -> ""

                line builder ("- " + inlineCode (path + position))
                str "preview" hit |> Option.iter (body builder)

                if flag "truncated" hit = Some true then
                    line builder "  Preview truncated."

                extras builder hit [ "path"; "line"; "byte_column"; "kind"; "preview"; "truncated" ]
            else
                body builder (pretty hit)

        extras builder value [ "hits"; "continuation"; "complete"; "skipped" ]

    let private appendPatch (builder: StringBuilder) (value: JsonElement) =
        for name, label in [ "confirmed", "Changed"; "unresolved", "Unresolved" ] do
            match items name value with
            | Some paths ->
                line builder (sprintf "%s (%d):" label paths.Length)

                for path in paths do
                    if path.ValueKind = JsonValueKind.String then
                        line builder ("- " + inlineCode (path.GetString() |> nonNull))
                    else
                        body builder (pretty path)
            | None -> ()

        optionalLabel builder "Problem" "problem" value
        extras builder value [ "confirmed"; "unresolved"; "intended"; "problem" ]

    let private appendShell (builder: StringBuilder) (value: JsonElement) =
        match str "execution_target" value with
        | Some "host" -> line builder "Execution target: backend host."
        | Some "sandbox" -> line builder "Execution target: Docker Sandbox."
        | Some other -> labelled builder "Execution target" other
        | None -> ()

        field "execution_scope" value
        |> Option.iter (fun scope -> optionalLabel builder "Workspace" "workspace" scope)

        match str "status" value, str "command_state" value, num "exit_code" value with
        | Some "ok", Some state, Some code -> line builder (sprintf "Command %s (exit %d)." (inlineCode state) code)
        | Some "ok", Some state, None -> line builder (sprintf "Command %s." (inlineCode state))
        | Some status, _, _ -> line builder (sprintf "Command result: %s." (inlineCode status))
        | _ -> line builder "Command result."

        optionalLabel builder "Reason" "reason" value
        optionalLabel builder "State reason" "state_reason" value

        if str "capture_state" value = Some "incomplete" then
            line builder "Output capture is incomplete."

            num "first_missing_byte" value
            |> Option.iter (fun position -> line builder (sprintf "First missing byte: %d." position))

            optionalLabel builder "Capture reason" "capture_reason" value

        match num "output_start" value, num "output_end" value with
        | Some start, Some ending -> line builder (sprintf "Output bytes %d–%d." start ending)
        | _ -> ()

        if flag "more_output" value = Some true then
            line builder "More output is available."

        if flag "ownership_complete" value = Some false then
            line builder "Output ownership is incomplete."

        if str "output_delivery" value = Some "content_ref" then
            line builder "Output retained as a content reference."

        extras
            builder
            value
            [ "status"
              "execution_target"
              "execution_scope"
              "approval"
              "transport"
              "session"
              "command_state"
              "exit_code"
              "state_reason"
              "capture_state"
              "first_missing_byte"
              "capture_reason"
              "input_closed"
              "output_start"
              "output_end"
              "more_output"
              "ownership_complete"
              "output_delivery"
              "reason" ]

    let private appendArguments tool (builder: StringBuilder) (value: JsonElement) =
        match tool with
        | "open" ->
            optionalLabel builder "Path" "path" value
            optionalLabel builder "Content digest" "digest" value

            num "offset" value
            |> Option.iter (fun number -> line builder (sprintf "Offset: %d" number))

            num "max_bytes" value
            |> Option.iter (fun number -> line builder (sprintf "Maximum bytes: %d" number))

            extras builder value [ "path"; "digest"; "offset"; "max_bytes" ]
        | "search" ->
            optionalLabel builder "Query" "query" value
            optionalLabel builder "Path" "path" value
            optionalLabel builder "Mode" "mode" value
            optionalLabel builder "Continuation" "continuation" value

            num "page_size" value
            |> Option.iter (fun number -> line builder (sprintf "Page size: %d" number))

            extras builder value [ "query"; "path"; "mode"; "continuation"; "page_size" ]
        | "shell" ->
            optionalLabel builder "Operation" "operation" value
            optionalLabel builder "Command" "command" value
            optionalLabel builder "Directory" "cwd" value
            optionalLabel builder "Session" "session" value
            optionalLabel builder "Input" "input" value

            num "wait_ms" value
            |> Option.iter (fun number -> line builder (sprintf "Wait: %d ms" number))

            if
                field "eof" value
                |> Option.exists (fun item -> item.ValueKind = JsonValueKind.True)
            then
                line builder "End of input requested."

            if flag "terminal" value = Some true then
                line builder "Terminal requested."

            extras
                builder
                value
                [ "operation"
                  "command"
                  "cwd"
                  "session"
                  "input"
                  "wait_ms"
                  "eof"
                  "terminal" ]
        | "apply_patch" ->
            match items "changes" value with
            | Some changes ->
                line builder (sprintf "%d %s:" changes.Length (if changes.Length = 1 then "change" else "changes"))

                for change in changes do
                    if change.ValueKind = JsonValueKind.Object then
                        let kind = str "kind" change |> Option.defaultValue "change"
                        let path = str "path" change |> Option.defaultValue "(path unavailable)"
                        line builder ("- " + inlineCode kind + " " + inlineCode path)
                        optionalLabel builder "Expected digest" "expected_digest" change

                        for name, label in [ "content", "Content"; "old_text", "Old text"; "new_text", "New text" ] do
                            match str name change with
                            | Some text ->
                                line builder (label + ":")
                                body builder text
                            | None -> ()

                        extras builder change [ "kind"; "path"; "expected_digest"; "content"; "old_text"; "new_text" ]
                    else
                        body builder (pretty change)
            | None -> ()

            extras builder value [ "changes" ]
        | _ -> body builder (pretty value)

    let private format tool (raw: string) append =
        try
            use document = JsonDocument.Parse(raw)
            let root = document.RootElement

            match root.ValueKind with
            | JsonValueKind.Object ->
                let builder = StringBuilder()
                append tool builder root
                builder.ToString().TrimEnd([| '\n'; '\r' |])
            | JsonValueKind.String -> literal (root.GetString() |> nonNull)
            | _ -> literal (pretty root)
        with :? JsonException ->
            let start = raw.TrimStart()

            let prefix =
                if start.StartsWith('{') || start.StartsWith('[') then
                    "Raw text (possibly incomplete JSON):\n"
                else
                    "Tool text:\n"

            prefix + literal raw

    let arguments (tool: string) (raw: string) : string = format tool raw appendArguments

    /// Show the reviewed command without exposing protocol identifiers in the reading path.
    let hostRequest (raw: string) =
        try
            use document = JsonDocument.Parse raw
            let value = document.RootElement

            match str "operation" value, str "command" value, str "cwd" value, str "reason" value with
            | Some operation, Some command, Some directory, Some reason when
                operation = "run" && str "target" value = Some "host"
                ->
                let builder = StringBuilder()

                // Backend paths are presentation data, including when the client uses a different OS.
                let permissions = field "permissions" value

                let permissionFlag name =
                    permissions
                    |> Option.bind (field name)
                    |> Option.map (fun item -> item.GetBoolean())
                    |> Option.defaultValue false

                let permissionPaths name =
                    permissions
                    |> Option.bind (field name)
                    |> Option.map (fun item ->
                        item.EnumerateArray()
                        |> Seq.map (fun path -> path.GetString() |> nonNull)
                        |> Seq.toList)
                    |> Option.defaultValue []

                let unrestricted = permissionFlag "unrestricted"

                line
                    builder
                    (if unrestricted then
                         "Backend host · unrestricted account access · outside Docker."
                     else
                         "Backend host · native resource sandbox · outside Docker.")

                if not unrestricted then
                    line builder "Workspace: read/write. Runtime: read-only."

                    line
                        builder
                        (if permissionFlag "network" then
                             "Network: enabled."
                         else
                             "Network: disabled.")

                    for path in permissionPaths "read" do
                        labelled builder "Extra read" path

                    for path in permissionPaths "write" do
                        labelled builder "Extra write" path

                labelled builder "Directory" directory
                labelled builder "Request reason" reason
                line builder "Command:"
                body builder command
                Some(builder.ToString().TrimEnd())
            | Some "interact", _, _, Some reason ->
                let builder = StringBuilder()
                line builder "Backend host · separately reviewed input · existing process scope."
                optionalLabel builder "Process" "session" value
                labelled builder "Request reason" reason
                optionalLabel builder "Input" "input" value

                if
                    field "eof" value
                    |> Option.exists (fun item -> item.ValueKind = JsonValueKind.True)
                then
                    line builder "Close stdin after input."

                Some(builder.ToString().TrimEnd())
            | _ -> None
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? ArgumentException -> None

    let output (tool: string) (raw: string) : string =
        format tool raw (fun selected builder value ->
            match selected with
            | "open" when field "text" value |> Option.isSome -> appendOpen builder value
            | "search" when field "hits" value |> Option.isSome -> appendSearch builder value
            | "apply_patch" when field "confirmed" value |> Option.isSome -> appendPatch builder value
            | "shell" when field "status" value |> Option.isSome -> appendShell builder value
            | "ask_user" when str "status" value = Some "awaiting_answer" ->
                optionalLabel builder "Question" "question" value

                items "options" value
                |> Option.defaultValue []
                |> List.iteri (fun index option ->
                    labelled builder (string (index + 1: int)) (option.GetString() |> nonNull))

                line builder "Open Answer question to select a choice or enter your own answer."
            | _ -> body builder (pretty value))

    /// The conversation shows content and its limits; exact ranges remain in diagnostics.
    let readableOutput (tool: string) (raw: string) : string =
        if tool <> "open" then
            output tool raw
        else
            format tool raw (fun _ builder value ->
                match field "text" value with
                | Some text ->
                    let partial =
                        (num "offset" value |> Option.exists (fun offset -> offset > 0L))
                        || (match num "end_offset" value, num "file_byte_length" value with
                            | Some ending, Some total -> ending < total
                            | _ -> false)

                    if partial then
                        line builder "Only part of the file was read."

                    if flag "text_truncated" value = Some true then
                        line builder "Text preview is truncated."

                    if flag "available" value = Some false then
                        line builder "Returned content could not be retained."

                    optionalLabel builder "Problem" "problem" value

                    match text.ValueKind with
                    | JsonValueKind.String ->
                        let content = text.GetString() |> nonNull

                        if content = "" && num "file_byte_length" value = Some 0L then
                            line builder "Empty file."
                        else
                            body builder content
                    | JsonValueKind.Null ->
                        line builder "Text preview unavailable; the returned content could not be decoded as text."
                    | _ -> body builder (pretty text)
                | None -> body builder (pretty value))

    /// Keep protocol fields and execution records available to an explicit details view.
    /// The ordinary transcript uses only the latest output projection.
    let detailProjection (tool: string) (call: ClientItem) (records: ClientItem list) : ToolDetailsProjection =
        let rawArguments =
            call.fullText.TryFind RecordField.Arguments
            |> Option.orElse call.arguments
            |> Option.orElseWith (fun () -> records |> List.tryPick _.arguments)

        { arguments = rawArguments |> Option.map (arguments tool)
          records =
            records
            |> List.sortBy (fun record -> record.recordPosition |> Option.defaultValue 0L, record.id) }

    /// Build the readable details body. Source records remain separate for exact
    /// load and copy actions, which always use the current conversation state.
    let detailText
        (target: string)
        (callItem: ClientItem)
        (projection: ToolDetailsProjection)
        (recordsLoaded: bool)
        (result: string option)
        (problem: string option)
        : string =
        let records =
            projection.records |> List.filter (fun record -> record.id <> callItem.id)

        let sections = ResizeArray<string>()
        sections.Add("## Arguments")
        sections.Add(projection.arguments |> Option.defaultValue "No retained arguments.")

        if records.IsEmpty then
            sections.Add(
                if recordsLoaded then
                    "No execution records were retained."
                else
                    "Execution records are loading or have not been retained yet."
            )

            result
            |> Option.filter (String.IsNullOrEmpty >> not)
            |> Option.iter (fun rawOutput -> sections.Add("## Result\n\n" + output target rawOutput))

        for record in records do
            let identity =
                record.record |> Option.map _.value |> Option.defaultValue "unavailable"

            let state =
                if record.state = ItemState.None then
                    ItemState.Unknown
                else
                    record.state

            let heading =
                if record.kind = ItemKind.Observation then
                    "CallObservation"
                else
                    "Diagnostic · " + record.kind.key

            sections.Add(
                "## "
                + heading
                + " · record position "
                + (record.recordPosition |> Option.map string |> Option.defaultValue "unknown")
                + "\n\nState: "
                + state.key
                + "\n\nSource identity:\n\n"
                + literal identity
            )

            let retained =
                record.fullText.TryFind RecordField.Text |> Option.defaultValue record.text

            if retained <> "" && record.arguments <> Some retained then
                sections.Add(
                    "Retained output:\n\n"
                    + (if record.kind = ItemKind.Observation then
                           output target retained
                       else
                           literal retained)
                )
            elif state = ItemState.Failed || state = ItemState.Blocked then
                sections.Add("The record failed without retained output.")
            elif
                state = ItemState.Waiting
                || state = ItemState.Unknown
                || state = ItemState.Indeterminate
            then
                sections.Add("No output is available yet; the outcome remains unresolved.")
            else
                sections.Add("No output was retained.")

            match record.availability with
            | Some ContentAvailability.Chunked when record.fullText.TryFind RecordField.Text |> Option.isNone ->
                sections.Add("Partial output · load the exact retained text to inspect the full result.")
            | Some ContentAvailability.Unavailable -> sections.Add("Retained output is unavailable.")
            | _ -> ()

            for index, part in List.indexed record.parts do
                let kind = part.kind
                let media = part.media_type |> Option.defaultValue ""
                let size = part.byte_length |> Option.defaultValue 0L

                if kind = ContentPartKind.Text then
                    let field = RecordField.Part index

                    let preview =
                        record.fullText.TryFind field
                        |> Option.defaultValue ((part.text |> Option.defaultValue ""))

                    sections.Add(sprintf "Part %d · text\n\n%s" (index + 1) (literal preview))
                else
                    sections.Add(
                        sprintf "Retained content part %d · %s · %s · %d bytes." (index + 1) kind.key media size
                    )

                    record.contentSlices.TryFind index
                    |> Option.iter (fun slice ->
                        sections.Add(
                            sprintf
                                "Loaded bytes %d–%d of %d."
                                (slice.range_start)
                                (slice.range_end)
                                (slice.byte_length)
                        ))

        problem
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.iter (fun value -> sections.Add("## Failure\n\n" + literal value))

        String.concat "\n\n" sections
