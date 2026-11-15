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


    let private jsonOptions =
        JsonSerializerOptions(
            WriteIndented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        )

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


    // Presentation text uses LF on every platform; AppendLine would emit CRLF on Windows.
    let private line (builder: StringBuilder) (value: string) =
        builder.Append(value).Append('\n') |> ignore

    /// "exit_code" reads as "Exit code".
    let private label (name: string) =
        let spaced = name.Replace('_', ' ').Trim()

        if spaced = "" then
            name
        else
            string<char> (Char.ToUpperInvariant spaced[0]) + spaced.Substring 1

    let private appendMember (builder: StringBuilder) (property: JsonProperty) =
        let name = label property.Name
        let value = property.Value

        match value.ValueKind with
        | JsonValueKind.String ->
            let text = value.GetString() |> nonNull

            if text.Contains('\n') || text.Contains('\r') then
                line builder (name + ":")
                line builder (literal text)
            else
                line builder (name + ": " + inlineCode text)
        | JsonValueKind.Number
        | JsonValueKind.True
        | JsonValueKind.False
        | JsonValueKind.Null -> line builder (name + ": " + value.GetRawText())
        | _ ->
            line builder (name + ":")
            line builder (literal (pretty value))

    /// Readable text for tool arguments or results: objects as labelled lines, multi-line strings
    /// as literal blocks, nested values as pretty JSON, and non-JSON text as literal text.
    let readable (raw: string) : string =
        try
            use document = JsonDocument.Parse(raw)
            let root = document.RootElement

            match root.ValueKind with
            | JsonValueKind.Object when root.GetPropertyCount() > 0 ->
                let builder = StringBuilder()

                for property in root.EnumerateObject() do
                    appendMember builder property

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

    /// Reading order follows the recorded part order. Equal text in two parts is
    /// still two pieces of content, and loaded text replaces only its own preview.
    let readableParts (renderText: int -> string -> string) (item: ClientItem) =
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

            if kind = ContentPartKind.Text then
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

    /// Keep protocol fields and execution records available to an explicit details view.
    /// The ordinary transcript uses only the latest output projection.
    let detailProjection (call: ClientItem) (records: ClientItem list) : ToolDetailsProjection =
        let rawArguments =
            call.fullText.TryFind RecordField.Arguments
            |> Option.orElse call.arguments
            |> Option.orElseWith (fun () -> records |> List.tryPick _.arguments)

        { arguments = rawArguments |> Option.map readable
          records =
            records
            |> List.sortBy (fun record -> record.recordPosition |> Option.defaultValue 0L, record.id) }

    /// Build the readable details body. Source records remain separate for exact
    /// load and copy actions, which always use the current conversation state.
    let detailText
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
            |> Option.iter (fun rawOutput -> sections.Add("## Result\n\n" + readable rawOutput))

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
                + (record.recordPosition
                   |> Option.map string<int64>
                   |> Option.defaultValue "unknown")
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
                           readable retained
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
