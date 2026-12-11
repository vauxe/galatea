namespace Galatea.App.Tools

open Galatea.Core
open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

/// Bounded text formatting for the read adapter.
module FileText =
    [<Literal>]
    let defaultLineLimit = 2000

    [<Literal>]
    let maximumLineCharacters = 2000

    [<Literal>]
    let maximumPageBytes = 24 * 1024

    let private preamble = Encoding.UTF8.GetPreamble()

    let private textBytes (bytes: byte array) =
        let span = ReadOnlySpan bytes

        if span.StartsWith(preamble.AsSpan()) then
            span.Slice preamble.Length
        else
            span

    let renderPage path offset limit (bytes: byte array) (cancellation: CancellationToken) =
        let continuation number =
            $"(More lines follow. Continue with offset %d{number}.)\n"

        let budget = maximumPageBytes - Utf8.byteCount (continuation Int32.MaxValue)
        let data = textBytes bytes
        let decoder = Utf8.decoder ()

        try
            // Reject invalid UTF-8 anywhere in the file, even on a short page.
            decoder.GetCharCount(data, true) |> ignore
            cancellation.ThrowIfCancellationRequested()
            let output = StringBuilder()
            let prefix = Array.zeroCreate<char> maximumLineCharacters
            let mutable position = 0
            let mutable number = 1
            let mutable shown = 0
            let mutable used = 0
            let mutable full = false

            while position < data.Length && shown < limit && not full do
                cancellation.ThrowIfCancellationRequested()
                let remaining = data.Slice position
                let newline = remaining.IndexOfAny(byte '\r', byte '\n')
                let length = if newline < 0 then remaining.Length else newline

                let separator =
                    if newline < 0 then
                        0
                    elif
                        length + 1 < remaining.Length
                        && remaining[length] = byte '\r'
                        && remaining[length + 1] = byte '\n'
                    then
                        2
                    else
                        1

                if number < offset then
                    number <- number + 1
                    position <- position + length + separator
                else
                    decoder.Reset()
                    let mutable consumed = 0
                    let mutable characters = 0
                    let mutable complete = false

                    decoder.Convert(
                        remaining.Slice(0, length),
                        prefix.AsSpan(),
                        true,
                        &consumed,
                        &characters,
                        &complete
                    )

                    let body = String(prefix, 0, characters)
                    let marker = if complete then "" else " [line truncated]"
                    let line = $"{number, 6}\t%s{body}%s{marker}\n"
                    let size = Utf8.byteCount line

                    if used + size > budget then
                        full <- true
                    else
                        output.Append line |> ignore
                        used <- used + size
                        shown <- shown + 1
                        number <- number + 1
                        position <- position + length + separator

            if data.IsEmpty then
                Ok "(The file is empty.)"
            elif number <= offset then
                Error $"The file has %d{number - 1} lines; offset %d{offset} is past the end."
            else
                if position < data.Length then
                    output.Append(continuation number) |> ignore

                Ok(output.ToString())
        with :? DecoderFallbackException ->
            Error $"%s{path} is not UTF-8 text."

/// Read text, images, and saved Session files under the host's read permissions.
module FileTools =
    [<Literal>]
    let internal maximumTextBytes = 20 * 1024 * 1024

    type internal ReadRequest =
        {
            path: string
            offset: int
            limit: int
        }

    let internal parseRead arguments =
        result {
            let! root = ToolJson.parseObject [ "path"; "offset"; "limit" ] arguments
            let! path = ToolJson.requiredString root "path"
            let! offset = ToolJson.optionalInt root "offset" 1 Int32.MaxValue
            let! limit = ToolJson.optionalInt root "limit" 1 Int32.MaxValue

            return
                {
                    path = path
                    offset = Option.defaultValue 1 offset
                    limit = Option.defaultValue FileText.defaultLineLimit limit
                }
        }

    let private sample (stream: FileStream) =
        let buffer = Array.zeroCreate<byte> 8192
        let count = stream.ReadAtLeast(buffer.AsSpan(), buffer.Length, false)
        Array.truncate count buffer

    let private runRead
        maximumImageBytes
        (detectMedia: byte array -> string)
        readImage
        (context: ToolContext)
        arguments
        cancellation
        =
        result {
            let! request = parseRead arguments

            let! path =
                ToolPaths.resolveReadable File.Exists (ToolPaths.scopeOf context) request.path
                |> Result.bind (ToolPaths.confirm context)

            do! check (not (Directory.Exists path)) $"%s{path} is a directory, not a file."
            do! check (File.Exists path) $"File not found: %s{path}"

            return!
                BoundedIO.tryFile (fun () ->
                    use stream = BoundedIO.openDirectNoFollowPath path
                    let prefix = sample stream

                    if (detectMedia prefix).StartsWith("image/", StringComparison.Ordinal) then
                        let bytes =
                            BoundedIO.readOpenFileWithPrefix maximumImageBytes "image file" prefix stream

                        readImage context path bytes
                    elif prefix.AsSpan().Contains 0uy then
                        Error $"%s{path} is a binary file and cannot be shown as text."
                    else
                        let bytes =
                            BoundedIO.readOpenFileWithPrefix maximumTextBytes "text file" prefix stream

                        FileText.renderPage path request.offset request.limit bytes cancellation
                        |> Result.map (fun page -> [ Part.Text page ]))
                |> Result.mapError (fun failure -> $"%s{path}: %s{failure.Message}")
                |> Result.bind id
        }

    let internal read maximumImageBytes detectMedia readImage : ToolAdapter =
        {
            spec =
                {
                    name = "read"
                    description =
                        "Read a file. `path` is absolute, relative to the working directory, or a Session file such as "
                        + "tasks/<id>.out (a task's output), results/<id>.txt (a saved result), or files/<name>. "
                        + $"Returns up to %d{FileText.defaultLineLimit} lines numbered from 1; use `offset` (first line) and `limit` "
                        + "(line count) for more. Image files (PNG, JPEG, GIF, WebP) return the image."
                    schema =
                        """{"type":"object","properties":{"path":{"type":"string","description":"Absolute path, path relative to the working directory, or Session file."},"offset":{"type":"integer","minimum":1,"description":"First line to read, from 1."},"limit":{"type":"integer","minimum":1,"description":"Number of lines to read."}},"required":["path"],"additionalProperties":false}"""
                }
            source = ToolSource.Local "Galatea"
            effect = ToolEffect.ReadOnly
            requiresWorkspace = true
            inlineWait = fun _ -> ToolInlineWait.milliseconds 30000u
            target =
                fun scope arguments ->
                    parseRead arguments
                    |> Result.bind (fun request -> ToolPaths.resolveReadable File.Exists scope request.path)
                    |> Result.map Target.Path
            run =
                fun context arguments cancellation ->
                    cancellation.ThrowIfCancellationRequested()

                    let outcome =
                        if context.settings.workspace = Workspace.None then
                            Outcome.Denied "This Session has no workspace."
                        else
                            match runRead maximumImageBytes detectMedia readImage context arguments cancellation with
                            | Ok parts -> Outcome.Returned parts
                            | Error reason -> Outcome.Failed reason

                    Task.FromResult(ToolResult.ofOutcome outcome)
        }
