namespace Galatea.Tui

open Galatea.App.Common
open Galatea.Protocol

open System
open System.Buffers
open System.Text.Encodings.Web
open System.Text.Json

/// Presentation only. The original Call content remains available to the caller.
module ToolPresentation =


    let private jsonOptions =
        JsonWriterOptions(Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

    let private numberCharacters = SearchValues.Create("0123456789.eE+-".AsSpan())

    let private numericStart (raw: string) (start: int) =
        let value = raw.AsSpan(start).TrimEnd()

        (value[0] <> '-' || (value.Length > 1 && Char.IsAsciiDigit value[1]))
        && not (value.ContainsAnyExcept numberCharacters)

    let private pretty (value: JsonElement) =
        JsonCodec.writeString jsonOptions value.WriteTo

    let private marker minimum (value: string) =
        let rec longestRun index run longest =
            if index = value.Length then
                longest
            elif value[index] = '`' then
                longestRun (index + 1) (run + 1) (max longest (run + 1))
            else
                longestRun (index + 1) 0 longest

        String.replicate (max minimum (longestRun 0 0 0 + 1)) "`"

    let private inlineCode (value: string) =
        let value =
            if value.Contains('\n') || value.Contains('\r') then
                JsonCodec.writeString jsonOptions (fun w -> w.WriteStringValue value)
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

    let fenced (language: string) (value: string) =
        let delimiter = marker 3 value

        delimiter
        + language
        + "\n"
        + value
        + (if value.EndsWith('\n') then "" else "\n")
        + delimiter

    let literal = fenced "text"

    /// "exit_code" reads as "Exit code".
    let private label (name: string) =
        let spaced = name.Replace('_', ' ').Trim()

        if spaced = "" then
            name
        else
            string<char>(Char.ToUpperInvariant spaced[0]) + spaced.Substring 1

    let private readableMember (property: JsonProperty) =
        let name = label property.Name
        let value = property.Value

        match value.ValueKind with
        | JsonValueKind.String ->
            let text = value.GetString() |> nonNull

            if text.Contains('\n') || text.Contains('\r') then
                name + ":\n" + literal text
            else
                name + ": " + inlineCode text
        | JsonValueKind.Number
        | JsonValueKind.True
        | JsonValueKind.False
        | JsonValueKind.Null -> name + ": " + value.GetRawText()
        | _ -> name + ":\n" + literal (pretty value)

    /// Readable text for tool arguments or results: objects as labelled lines, multi-line strings
    /// as literal blocks, nested values as pretty JSON, and non-JSON text as literal text.
    let readable (raw: string) : string =
        let mutable start = 0

        while start < raw.Length && Char.IsWhiteSpace raw[start] do
            start <- start + 1

        let fallback () =
            let prefix =
                if start < raw.Length && (raw[start] = '{' || raw[start] = '[') then
                    "Raw text (possibly incomplete JSON):\n"
                else
                    "Tool text:\n"

            prefix + literal raw

        let mayBeJson =
            start < raw.Length
            && (match raw[start] with
                | '{'
                | '['
                | '"' -> true
                | '-' -> numericStart raw start
                | 't' -> raw.AsSpan(start).TrimEnd().SequenceEqual("true".AsSpan())
                | 'f' -> raw.AsSpan(start).TrimEnd().SequenceEqual("false".AsSpan())
                | 'n' -> raw.AsSpan(start).TrimEnd().SequenceEqual("null".AsSpan())
                | digit -> Char.IsAsciiDigit digit && numericStart raw start)

        if mayBeJson then
            try
                use document = JsonDocument.Parse(raw)
                let root = document.RootElement

                match root.ValueKind with
                | JsonValueKind.Object when root.GetPropertyCount() > 0 ->
                    root.EnumerateObject() |> Seq.map readableMember |> String.concat "\n"
                | JsonValueKind.String -> literal (root.GetString() |> nonNull)
                | _ -> literal (pretty root)
            with :? JsonException ->
                fallback ()
        else
            fallback ()

    /// Reading order follows the recorded part order. Equal text in two parts is
    /// still two pieces of content, and loaded text replaces only its own preview.
    let readableParts (renderText: int -> string -> string) (item: ClientItem) =
        let parts =
            match item.parts with
            | [ HistoryPart.Text _ ] when ClientItem.hasConversationBody item && item.partCount = Some 1L ->
                [
                    HistoryPart.Text(
                        item.fullText.TryFind RecordField.Text
                        |> Option.defaultWith (fun () -> item.text)
                    )
                ]
            | parts -> parts

        let retained =
            parts
            |> List.mapi (fun index part ->
                let exactOr preview =
                    item.fullText.TryFind(RecordField.part index) |> Option.defaultValue preview

                match part with
                | HistoryPart.Text text ->
                    let exact = exactOr text
                    if exact = "" then "" else renderText index exact
                | HistoryPart.Saved(_, preview, _) -> "Text attachment · " + exactOr preview
                | HistoryPart.Image _ -> "Image attachment")

        let remaining =
            item.fullText
            |> Map.toList
            |> List.choose (function
                | RecordField.Part index, text when index.value >= parts.Length -> Some(renderText index.value text)
                | _ -> None)

        retained @ remaining
        |> List.filter (String.IsNullOrEmpty >> not)
        |> String.concat "\n\n"

    let diffText (item: ClientItem) =
        item.diff
        |> Option.map (fun preview ->
            let exact = item.fullText.TryFind RecordField.Diff

            let patch =
                defaultArg exact preview.text |> DisplayText.sanitize true None |> fenced "diff"

            if exact.IsNone && not preview.complete then
                patch + "\n\nPartial diff · more is available."
            else
                patch)

    let argumentsText (item: ClientItem) =
        item.fullText.TryFind RecordField.Arguments
        |> Option.orElse item.arguments
        |> Option.filter (fun text -> text.Trim() <> "" && text.Trim() <> "{}")
        |> Option.map readable

    let detailText (item: ClientItem) =
        let arguments =
            item.fullText.TryFind RecordField.Arguments
            |> Option.orElse item.arguments
            |> Option.map readable
            |> Option.defaultValue "No saved inputs."

        let output = item.fullText.TryFind RecordField.Text |> Option.defaultValue item.text

        [
            "## Arguments"
            arguments

            if output <> "" then
                match item.state with
                | ItemState.Failed
                | ItemState.Refused
                | ItemState.Interrupted
                | ItemState.Unknown -> "## Failure\n\n" + literal output
                | _ -> "## Result\n\n" + readable output

            for patch in Option.toList (diffText item) do
                "## Diff\n\n" + patch
        ]
        |> String.concat "\n\n"
