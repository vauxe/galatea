namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module internal RecallTool =
    let private encodePage (page: RecallPage) =
        let entries =
            page.entries
            |> List.map (fun entry ->
                let text, base64 =
                    try
                        Some(Utf8.decode entry.bytes), None
                    with :? Text.DecoderFallbackException ->
                        None, Some(Convert.ToBase64String entry.bytes)

                {| kind = entry.kind
                   id = entry.id
                   position = entry.position
                   recorded_at_ms = entry.recordedAt
                   source = entry.source
                   metadata = entry.metadata
                   availability =
                    if not entry.available then
                        "unavailable"
                    elif entry.offset = 0L && entry.bytes.LongLength = entry.byteLength then
                        "exact"
                    else
                        "reference"
                   byte_length = entry.byteLength
                   offset = entry.offset
                   next_offset = entry.offset + entry.bytes.LongLength
                   text = text
                   base64 = base64 |})

        JsonSerializer.SerializeToElement
            {| snapshot = page.snapshot
               entries = entries
               cursor = page.continuation |}

    let query (store: Store) session (root: JsonElement) =
        try
            let optional (name: string) =
                match root.TryGetProperty name with
                | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
                | _ -> None

            let text name =
                optional name
                |> Option.map (fun value ->
                    value.GetString()
                    |> Option.ofObj
                    |> Option.defaultWith (fun () -> invalidOp "Expected text."))

            let number name =
                optional name |> Option.map _.GetInt64()

            let allowed =
                [ "kind"
                  "id"
                  "session"
                  "scope"
                  "query"
                  "record_kind"
                  "source"
                  "record"
                  "from_ms"
                  "until_ms"
                  "cursor"
                  "page_size"
                  "offset"
                  "max_bytes" ]

            for field in root.EnumerateObject() do
                if not (List.contains field.Name allowed) then
                    invalidOp ("Unknown recall field: " + field.Name)

            let filter =
                { scope = text "scope" |> Option.defaultValue "history"
                  query = text "query"
                  kind = text "record_kind"
                  source = text "source"
                  identity = text "record"
                  fromTime = number "from_ms"
                  untilTime = number "until_ms" }

            let pageSize = number "page_size" |> Option.defaultValue 8L
            let maximumBytes = number "max_bytes" |> Option.defaultValue 2048L

            if pageSize < 1L || pageSize > 32L || maximumBytes < 1L || maximumBytes > 16_384L then
                invalidOp "Recall bounds are invalid."

            let id = text "id" |> Option.defaultValue ""

            let rec fit (page: RecallPage) =
                let payload = encodePage page
                let encoded = Protocol.encode (Notification.Query("recall", id, payload))

                if Utf8.byteCount encoded <= ClientLimits.maxObjectUtf8Bytes then
                    Ok payload
                elif page.entries.Length > 1 then
                    fit (page.Take(page.entries.Length - 1))
                else
                    Error "Recall record exceeds the response byte limit."

            store.Recall(
                session,
                filter,
                text "cursor",
                int pageSize,
                number "offset" |> Option.defaultValue 0L,
                int maximumBytes
            )
            |> Result.bind fit
        with
        | :? StoreFailure -> reraise ()
        | failure -> Error failure.Message

    let create limits (store: Store) =
        let body value =
            Content.text limits value |> Failures.require

        let declaration =
            ToolContracts.declaration
                "recall"
                "Search retained Session history or content metadata. Cursors freeze the history snapshot and may return empty pages during bounded scans. Read a large record with record, offset, and max_bytes; a record slice may use base64 at UTF-8 boundaries."
                """{"type":"object","properties":{"scope":{"type":"string","enum":["history","content"]},"query":{"type":"string"},"record_kind":{"type":"string","enum":["input","call","attempt","content"]},"source":{"type":"string"},"record":{"type":"string"},"from_ms":{"type":"integer"},"until_ms":{"type":"integer"},"cursor":{"type":"string"},"page_size":{"type":"integer","minimum":1,"maximum":32},"offset":{"type":"integer","minimum":0},"max_bytes":{"type":"integer","minimum":1,"maximum":16384}},"additionalProperties":false}"""

        { declaration = declaration
          isAvailable = fun _ -> true
          bind = ToolAdapter.binding (declaration.contractKey) ReplayPolicy.Repeatable (fun _ _ -> Ok None)
          reconcile = None
          execute =
            fun context call cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    match
                        MachineJson.parseObject "recall arguments" (ExactText.value call.arguments)
                        |> Result.bind (query store context.session)
                    with
                    | Error reason -> return CallOutcome.Refused(Problem.create (body reason))
                    | Ok result ->
                        let text = result.GetRawText()

                        match Content.text limits text with
                        | Ok content -> return CallOutcome.Returned(ToolOutput.Content(Some content))
                        | Error _ ->
                            let reference = store.CaptureContent(limits, "application/json", Utf8.encode text)

                            return
                                CallOutcome.Returned(
                                    ToolOutput.Content(
                                        Some(
                                            AgentContent.tryCreate limits [ ContentPart.Reference reference ]
                                            |> Failures.require
                                        )
                                    )
                                )
                } }
