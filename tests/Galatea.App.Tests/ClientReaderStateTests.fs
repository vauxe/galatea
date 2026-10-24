module Galatea.App.ClientReaderStateTests

open System
open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.Tui

let private toolItem id kind sequence state text =
    { id = id
      kind = kind
      label = "shell"
      textContent = ClientText.ofString text
      source = ClientItemSource.Record sequence
      state = state
      call = Some "call-1"
      turn = None

      record = Some("record:" + id)
      arguments = None
      parts = []
      availability = None
      partCount = None
      fullText = Map.empty
      contentSlices = Map.empty
      metadata = None }

let tests =
    testList
        "client reader state"
        [ testList
              "unit"
              [ testCase "output display and copy reject malformed boundaries without losing the source"
                <| fun () ->
                    let original = toolItem "output" "context" 1L "complete" "prefix:out"
                    let initial = ClientState.create "/project" "main"

                    for offset, length, expected in
                        [ "7", "3", Some "out"
                          "0", "0", Some ""
                          "null", "null", None
                          "\"7\"", "3", None
                          "7", "false", None
                          "7", "0.5", None
                          "-1", "3", None
                          "7", "4", None
                          "9223372036854775808", "3", None ] do
                        use metadata =
                            JsonDocument.Parse(sprintf "{\"output_offset\":%s,\"output_length\":%s}" offset length)

                        let item =
                            { original with
                                metadata = Some(metadata.RootElement.Clone()) }

                        let state =
                            { initial with
                                conversations =
                                    initial.conversations.Add(
                                        "main",
                                        { initial.conversations["main"] with
                                            items = Map.ofList [ item.id, item ] }
                                    ) }

                        let next, effects =
                            ClientState.update (ClientEvent.Act(ClientAction.CopyItem(item.id, "output"))) state

                        Expect.equal next.conversations["main"].items[item.id] item "source stays intact"

                        Expect.equal
                            (ClientItem.displayText "Unavailable" item)
                            (Option.defaultValue "Unavailable" expected)
                            "display follows the same boundary contract"

                        match expected with
                        | Some text -> Expect.equal effects [ ClientEffect.Copy text ] "copy uses the exact output span"
                        | None ->
                            Expect.isEmpty effects "malformed coordinates cannot produce a clipboard effect"
                            Expect.isSome next.notice "copy failure is explicit"
                testCase "retained slices reject missing fields, wrong types, duplicates and inconsistent bytes"
                <| fun () ->
                    let record =
                        """{"entry":"entry","field":"text","range_start":0,"range_end":3,"total_bytes":3,"complete":true,"text":"abc"}"""

                    let content =
                        """{"digest":"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad","media_type":"text/plain; charset=utf-8","range_start":0,"range_end":3,"byte_length":3,"complete":true,"base64":"YWJj","text":"abc"}"""

                    let mutations json required decode =
                        let parse text =
                            use document = JsonDocument.Parse(text: string)
                            decode document.RootElement

                        Expect.isOk (parse json) "valid response"

                        for name in required do
                            let node = (System.Text.Json.Nodes.JsonNode.Parse(json) |> nonNull).AsObject()
                            node.Remove name |> ignore
                            Expect.isError (parse (node.ToJsonString())) ("missing " + name)

                            for invalid in [ "null"; "[]"; "{}" ] do
                                let node = (System.Text.Json.Nodes.JsonNode.Parse(json) |> nonNull).AsObject()
                                node[name] <- System.Text.Json.Nodes.JsonNode.Parse invalid
                                Expect.isError (parse (node.ToJsonString())) ("invalid " + name)

                        Expect.isError
                            (parse (json.Replace("\"range_start\":0", "\"range_start\":0,\"range_start\":0")))
                            "duplicate field"

                        Expect.isError
                            (parse (json.Replace("\"range_start\":0", "\"range_start\":-1")))
                            "negative range"

                        Expect.isError (parse (json.Replace("\"range_end\":3", "\"range_end\":2"))) "inconsistent range"

                        Expect.isError
                            (parse (json.Replace("\"complete\":true", "\"complete\":false")))
                            "inconsistent completion"

                    mutations
                        record
                        [ "entry"
                          "field"
                          "range_start"
                          "range_end"
                          "total_bytes"
                          "complete"
                          "text" ]
                        (RecordTextSlice.tryDecode >> Result.map ignore)

                    mutations
                        content
                        [ "digest"
                          "media_type"
                          "range_start"
                          "range_end"
                          "byte_length"
                          "complete"
                          "base64" ]
                        (ContentSlice.tryDecode >> Result.map ignore)

                    use validContent = JsonDocument.Parse content

                    Expect.equal
                        (ContentSlice.tryDecode validContent.RootElement |> Result.map _.media_type)
                        (Ok "text/plain; charset=utf-8")
                        "preserve the retained content media type"

                    for invalid in [ "\"\""; "\" \""; "false"; "42" ] do
                        use malformed =
                            JsonDocument.Parse(content.Replace("\"text/plain; charset=utf-8\"", invalid))

                        Expect.isError (ContentSlice.tryDecode malformed.RootElement) "invalid content media type"

                    use empty =
                        JsonDocument.Parse
                            """{"entry":"entry","field":"text","range_start":0,"range_end":0,"total_bytes":0,"complete":true,"text":""}"""

                    Expect.isOk (RecordTextSlice.tryDecode empty.RootElement) "explicit empty text is valid"
                    use inconsistent = JsonDocument.Parse(content.Replace("YWJj", "YWJk"))
                    Expect.isError (ContentSlice.tryDecode inconsistent.RootElement) "preview must match exact bytes"
                testCase "malformed text completion preserves the source and retires copy intent"
                <| fun () ->
                    let item =
                        { toolItem "entry" "assistant" 1L "complete" "visible preview" with
                            availability = Some "chunked" }

                    let initial = ClientState.create "/project" "main"

                    let state =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "session"
                                        items = Map.ofList [ item.id, item ] }
                                ) }

                    let loading, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopyItem(item.id, "text"))) state

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send request -> Some(Request.id request)
                            | _ -> None)

                    let malformed =
                        JsonSerializer.SerializeToElement
                            {| entry = item.id
                               field = "text"
                               complete = true |}

                    let rejected, effects =
                        ClientState.update
                            (ClientEvent.Received(HistoryResponseFixtures.notification (id, malformed)))
                            loading

                    Expect.equal
                        rejected.conversations["main"].items[item.id]
                        item
                        "source and completeness are unchanged"

                    Expect.isNone rejected.pendingCopy "malformed completion cannot leave a copy action armed"
                    Expect.isEmpty effects "nothing is copied"
                    Expect.isFalse (rejected.pending.ContainsKey id) "failed request is retired"
                    Expect.isNonEmpty (ClientState.noticeDetails rejected) "failure remains visible"
                testCase "append ancestry distinguishes shared revisions from equal text replacements"
                <| fun _ ->
                    let first = ClientText.append "first" (ClientText.ofString "")
                    let second = first |> ClientText.append "中" |> ClientText.append "last"
                    Expect.equal (ClientText.tryAppended first second) (Some "中last") "only new segments are read"
                    Expect.equal (ClientText.tryAppended second first) None "a shorter revision is not an append"

                    Expect.equal
                        (ClientText.tryAppended first (ClientText.ofString "firstlast"))
                        None
                        "replacement has no ancestry"

                    for content in [ first; second ] do
                        match content with
                        | ClientText.Segmented(_, _, text) ->
                            Expect.isFalse text.IsValueCreated "proving ancestry does not flatten source"
                        | _ -> failtest "expected segmented source"

                    let original = ClientText.ofString "base"

                    Expect.equal
                        (ClientText.tryAppended original (ClientText.append "tail" original))
                        (Some "tail")
                        "complete source can start a stream"
                testCase "retained record text accumulates immutable chunks until completion"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let item = toolItem "entry" "assistant" 1L "complete" "preview"

                    let state =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "session"
                                        items = Map.ofList [ item.id, item ] }
                                ) }

                    let loading, _ =
                        ClientState.update (ClientEvent.Act(ClientAction.LoadRecordText(item.id, "text"))) state

                    let firstText, secondText = "中文", String.replicate 16384 "x"
                    let firstBytes = int64 (System.Text.Encoding.UTF8.GetByteCount firstText)
                    let total = firstBytes + int64 secondText.Length

                    let answer start finish complete text (state: ClientSnapshot) =
                        let request =
                            state.pending
                            |> Map.toSeq
                            |> Seq.find (fun (_, pending) -> pending.operation = "record_text")
                            |> fst

                        ClientState.update
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification (
                                    request,
                                    JsonSerializer.SerializeToElement
                                        {| entry = item.id
                                           field = "text"
                                           range_start = start
                                           range_end = finish
                                           total_bytes = total
                                           complete = complete
                                           text = text |}
                                )
                            ))
                            state
                        |> fst

                    let partial = answer 0L firstBytes false firstText loading

                    let _, accumulated =
                        partial.recordProgress["main", item.id, item.record.Value, "text"]

                    match accumulated with
                    | ClientText.Segmented(_, _, text) ->
                        Expect.isFalse text.IsValueCreated "partial responses stay segmented"
                    | _ -> failtest "expected retained segments"

                    let completed = answer firstBytes total true secondText partial
                    Expect.isEmpty completed.recordProgress "completion retires progress"

                    Expect.equal
                        completed.conversations["main"].items[item.id].fullText["text"]
                        (firstText + secondText)
                        "full text preserves chunk order and Unicode"

                    Expect.equal (ClientText.materialize accumulated) firstText "older progress is immutable"
                testCase "source replacement clears selection before drawing and does not resurrect it"
                <| fun _ ->
                    let initial = ClientState.create "/project" "draft"

                    let replace text (state: ClientSnapshot) =
                        let reader =
                            { kind = "files"
                              path = "sample.txt"
                              request = None
                              data =
                                Some(
                                    ClientPanelData.WorkspaceText
                                        { path = "sample.txt"
                                          version = text
                                          text = Some text
                                          rangeStart = 0L
                                          rangeEnd = int64 (System.Text.Encoding.UTF8.GetByteCount(text: string))
                                          totalBytes = int64 (System.Text.Encoding.UTF8.GetByteCount text)
                                          mediaType = Some "text/plain"
                                          comparison = None
                                          lineStart = None }
                                )
                              notice = None }

                        { state with
                            conversations =
                                state.conversations.Add(
                                    "draft",
                                    { state.conversations["draft"] with
                                        reader = Some reader }
                                ) }
                        |> TerminalPanelState.reconcileReaders

                    let loaded = replace "before" initial
                    let reader = loaded.interaction.readers["draft:reader"]

                    let selected =
                        reader
                            .BeginSelection(
                                { entryId = reader.Entries.Head.id
                                  offset = 0 }
                            )
                            .ExtendSelection(
                                { entryId = reader.Entries.Head.id
                                  offset = 6 }
                            )

                    let selectedState =
                        { loaded with
                            interaction =
                                { loaded.interaction with
                                    readers = loaded.interaction.readers.Add("draft:reader", selected) } }

                    let changed = replace "after" selectedState
                    let reverted = replace "before" changed
                    Expect.equal selected.SelectedText "before" "old snapshot is retained"

                    Expect.isNone
                        changed.interaction.readers["draft:reader"].Selection
                        "accepted source clears touching selection"

                    Expect.isNone
                        reverted.interaction.readers["draft:reader"].Selection
                        "restoring text does not restore old selection"
                testCase "reader identity distinguishes versions and ranges while preserving append selections"
                <| fun () ->
                    let reader version start text =
                        { kind = "files"
                          path = "sample.txt"
                          request = None
                          notice = None
                          data =
                            Some(
                                ClientPanelData.WorkspaceText
                                    { path = "sample.txt"
                                      version = version
                                      text = Some text
                                      rangeStart = start
                                      rangeEnd = start + int64 text.Length
                                      totalBytes = 100L
                                      mediaType = Some "text/plain"
                                      comparison = None
                                      lineStart = None }
                            ) }

                    let source = reader "v1" 0L "abc" |> TerminalPanelState.sourceEntry |> Option.get

                    let selected =
                        TranscriptState()
                            .SetEntries([ source ])
                            .BeginSelection({ entryId = source.id; offset = 0 })
                            .ExtendSelection({ entryId = source.id; offset = 3 })

                    for version, start in [ "v2", 0L; "v1", 10L ] do
                        let replacement =
                            reader version start "abc" |> TerminalPanelState.sourceEntry |> Option.get

                        Expect.isNone
                            (selected.SetEntries([ replacement ]).Selection)
                            "equal bytes from a different source invalidate selection"

                    let appended =
                        reader "v1" 0L "abcdef" |> TerminalPanelState.sourceEntry |> Option.get

                    Expect.equal
                        (selected.SetEntries([ appended ]).SelectedText)
                        "abc"
                        "same source append preserves selected bytes"

                    let capture =
                        { token = "one"
                          digest = "digest"
                          media_type = "text/plain"
                          byte_length = 3L
                          preview = Some "abc"
                          preview_truncated = false
                          origin = CaptureOrigin.File("sample.txt", 0L, 3L) }

                    let captured value =
                        { reader "v1" 0L "abc" with
                            data = Some(ClientPanelData.Workspace(WorkspaceReply.Capture value)) }
                        |> TerminalPanelState.sourceEntry
                        |> Option.get

                    let first = captured capture
                    let second = captured { capture with token = "two" }
                    Expect.equal first.text "abc" "capture source can be prepared without union serialization"
                    Expect.notEqual first.id second.id "different captures have different source identities"

                testCase "generated panel source replacement is committed before reuse"
                <| fun () ->
                    let mutable current = ClientState.create "/project" "main"

                    current <-
                        { current with
                            panel =
                                Some
                                    { name = "notice"
                                      request = None
                                      data = None
                                      notice = None } }

                    let panels =
                        TerminalPanels
                            { target = "main"
                              current = (fun () -> current)
                              dispatch = ignore
                              append = (fun _ _ -> ())
                              palette = (fun () -> TerminalTheme.create None)
                              reconnect = ignore
                              openLink = ignore
                              revealResult = ignore }

                    let prepare text =
                        current <-
                            { current with
                                feedback = ClientFeedback.report "test" text (Some "main") text ClientFeedback.empty }

                        let mutable prepared = Map.empty

                        panels.Render(
                            current,
                            width = 80,
                            height = 24,
                            prepareReader = (fun key reader -> prepared <- prepared.Add(key, reader))
                        )
                        |> ignore

                        current <- TerminalPanelState.commitPrepared prepared current

                    let recovered =
                        { target = "main"
                          text = "same text"
                          references = []
                          editor = Galatea.Terminal.TextEditor()
                          admission = "unknown" }

                    current <-
                        { current with
                            recoveredDrafts = Map.ofList [ "one", recovered; "two", recovered ] }

                    prepare "original"

                    Expect.isTrue
                        (current.interaction.readers.ContainsKey "main:notice:recovered-one")
                        "first recovered message has its own reader"

                    Expect.isTrue
                        (current.interaction.readers.ContainsKey "main:notice:recovered-two")
                        "equal second message has an independent reader"

                    let key = "main:notice:summary"
                    let reader = current.interaction.readers[key]

                    let selected =
                        reader
                            .BeginSelection(
                                { entryId = reader.Entries.Head.id
                                  offset = 0 }
                            )
                            .ExtendSelection(
                                { entryId = reader.Entries.Head.id
                                  offset = 3 }
                            )

                    current <-
                        { current with
                            interaction =
                                { current.interaction with
                                    readers = current.interaction.readers.Add(key, selected) } }

                    prepare "replacement"
                    Expect.isNone current.interaction.readers[key].Selection "replacement clears saved selection"
                    prepare "original"

                    Expect.isNone
                        current.interaction.readers[key].Selection
                        "restoring content does not resurrect selection"

                testCase "confirmed explicit copy clears its selection without moving the reader"
                <| fun _ ->
                    let entry =
                        { id = "message"
                          kind = TranscriptKind.Message
                          label = "Agent"
                          text = "0123456789abcdefghijklmnop\nsecond line\nthird line\nfourth line"
                          state = "complete"
                          target = None
                          complete = true
                          expanded = true }

                    let selected =
                        TranscriptState()
                            .SetEntries([ entry ])
                            .Layout(12, 2)
                            .Scroll(2)
                            .ScrollHorizontal(3)
                            .BeginSelection({ entryId = entry.id; offset = 10 })
                            .ExtendSelection({ entryId = entry.id; offset = 13 })

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers = initial.interaction.readers.Add("main", selected) } }

                    let copying, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopySelection "main")) initial

                    let snapshot =
                        match effects with
                        | [ ClientEffect.CopySelection("main", snapshot) ] -> snapshot
                        | _ -> failtestf "Expected one explicit selection copy, got %A" effects

                    Expect.equal snapshot.SelectedText "abc" "the copy carries the selected source text"
                    Expect.equal copying.interaction.readers["main"].Selection selected.Selection "copy remains pending"

                    let copied, followup =
                        ClientState.update (ClientEvent.SelectionCopied("main", snapshot)) copying

                    Expect.isEmpty followup "clipboard confirmation has no further effect"
                    let reader = copied.interaction.readers["main"]
                    Expect.isNone reader.Selection "successful clipboard confirmation clears the copied selection"
                    Expect.equal reader.Cursor selected.Cursor "confirmation keeps the reading cursor"
                    Expect.equal reader.Top selected.Top "confirmation keeps the vertical position"

                    Expect.equal
                        reader.HorizontalOffset
                        selected.HorizontalOffset
                        "confirmation keeps horizontal position"

                    Expect.equal reader.Follow selected.Follow "confirmation keeps follow mode"
                testCase "late copy confirmation cannot clear a new selection at the same source range"
                <| fun _ ->
                    let entry =
                        { id = "message"
                          kind = TranscriptKind.Message
                          label = "Agent"
                          text = "repeat repeat"
                          state = "complete"
                          target = None
                          complete = true
                          expanded = true }

                    let position offset = { entryId = entry.id; offset = offset }

                    let selected =
                        TranscriptState()
                            .SetEntries([ entry ])
                            .Layout(20, 3)
                            .BeginSelection(position 0)
                            .ExtendSelection(position 6)

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers = initial.interaction.readers.Add("main", selected) } }

                    let copying, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopySelection "main")) initial

                    let snapshot =
                        match effects with
                        | [ ClientEffect.CopySelection("main", snapshot) ] -> snapshot
                        | _ -> failtestf "Expected one explicit selection copy, got %A" effects

                    let reselected =
                        selected.ClearSelection().BeginSelection(position 0).ExtendSelection(position 6)

                    Expect.equal
                        reselected.Selection
                        snapshot.Selection
                        "new selection uses the same source coordinates"

                    Expect.equal reselected.SelectedText snapshot.SelectedText "new selection uses the same text"

                    let current =
                        { copying with
                            interaction =
                                { copying.interaction with
                                    readers = copying.interaction.readers.Add("main", reselected) } }

                    let afterLateCopy, followup =
                        ClientState.update (ClientEvent.SelectionCopied("main", snapshot)) current

                    Expect.isEmpty followup "late confirmation has no further effect"

                    Expect.equal
                        afterLateCopy.interaction.readers["main"].Selection
                        reselected.Selection
                        "new selection survives"

                    Expect.equal
                        afterLateCopy.interaction.readers["main"].SelectedText
                        "repeat"
                        "new text remains selected"
                testCase "default tool projection shows only the latest output and keeps diagnostics separate"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let conversation = initial.conversations["main"]
                    let argumentText = "{\"command\":\"very sensitive operation\"}"

                    let call =
                        { toolItem "call:call-1" "tool" 1L "failed" argumentText with
                            label = "shell"
                            arguments = Some argumentText }

                    let previous =
                        { toolItem "observation:old" "observation" 2L "returned" "stale successful output" with

                            availability = Some "exact" }

                    let latest =
                        { toolItem "observation:new" "observation" 3L "failed" "latest failure output" with

                            availability = Some "chunked" }

                    let conversation =
                        { conversation with
                            items = conversation.items.Add(call.id, call)
                            toolDetails = conversation.toolDetails.Add("call-1", [ latest; call; previous ]) }

                    let state =
                        { initial with
                            conversations = initial.conversations.Add("main", conversation) }

                    let projected =
                        ClientPresentation.reconcileInteraction ClientPreferences.defaults 80 24 state

                    let text =
                        projected.interaction.readers["main"].Entries
                        |> List.find (fun entry -> entry.id = call.id)
                        |> _.text

                    let entry = projected.interaction.readers["main"].Entry call.id |> Option.get
                    Expect.stringContains entry.label "failed" "failure stays visible in the tool header"

                    Expect.isFalse
                        (text.Contains("**Output", StringComparison.Ordinal))
                        "the result needs no duplicate output heading"

                    Expect.stringContains text "latest failure output" "the latest output is readable"
                    Expect.stringContains text "Partial output" "preview incompleteness remains explicit"

                    let rendered =
                        projected.interaction.readers["main"].Rows
                        |> Array.map _.text
                        |> String.concat "\n"

                    Expect.stringContains rendered "latest failure output" "default rendering shows the result"

                    Expect.isFalse
                        (text.Contains("very sensitive operation", StringComparison.Ordinal))
                        "arguments stay out of ordinary expansion"

                    Expect.isFalse
                        (text.Contains("stale successful output", StringComparison.Ordinal))
                        "an earlier observation is not presented as the current result"

                    let details =
                        ToolPresentation.detailProjection "shell" call [ latest; call; previous ]

                    Expect.stringContains
                        details.arguments.Value
                        "very sensitive operation"
                        "arguments remain explicitly available"

                    Expect.equal
                        (details.records |> List.map _.id)
                        [ "call:call-1"; "observation:old"; "observation:new" ]
                        "the explicit projection retains all source records in sequence order"
                testCase "default conversation shows reasoning and consecutive reads individually"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"

                    let entries =
                        [ { toolItem "reason" "reasoning" 1L "complete" "reasoning text" with
                              call = None
                              label = "Reasoning" }
                          { toolItem "read-one" "tool" 2L "returned" "first file contents" with
                              call = Some "one"
                              label = "open" }
                          { toolItem "read-two" "tool" 3L "returned" "second file contents" with
                              call = Some "two"
                              label = "open" } ]

                    let state =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        items = entries |> List.map (fun item -> item.id, item) |> Map.ofList }
                                ) }

                    let projected =
                        ClientPresentation.reconcileInteraction ClientPreferences.defaults 80 24 state

                    let reader = projected.interaction.readers["main"]

                    Expect.equal
                        (reader.Entries |> List.map _.id)
                        [ "reason"; "read-one"; "read-two" ]
                        "source order stays visible"

                    let rendered = reader.Rows |> Array.map _.text |> String.concat "\n"

                    for text in [ "reasoning text"; "first file contents"; "second file contents" ] do
                        Expect.stringContains rendered text "short output needs no expansion"
                testCase "stream deltas retain immutable segments and materialize once per revision"
                <| fun _ ->
                    let chunk = String.replicate 64 "x"
                    let initial = ClientState.create "/project" "main"

                    let addChunk (state: ClientSnapshot) =
                        ClientState.update
                            (ClientEvent.Received(Notification.Delta("main", "turn", false, chunk)))
                            state
                        |> fst

                    let first = addChunk initial
                    let firstItem = first.conversations["main"].items["stream:turn"]
                    let firstText = firstItem.text

                    let streamed = [ 1..4095 ] |> List.fold (fun state _ -> addChunk state) first

                    let current = streamed.conversations["main"].items["stream:turn"]

                    match current.textContent with
                    | ClientText.Segmented(chunks, length, materialized) ->
                        Expect.equal chunks.Length 4096 "each delta stays as one immutable segment"
                        Expect.equal length (4096 * chunk.Length) "the accumulated length is tracked"
                        Expect.isFalse materialized.IsValueCreated "deltas do not flatten their prior source"
                    | ClientText.Complete _ -> failtest "stream content remains segmented until read"

                    Expect.equal current.text (String.replicate (4096 * chunk.Length) "x") "reading yields ordered text"

                    Expect.isTrue
                        (obj.ReferenceEquals(current.text, current.text))
                        "a materialized revision reuses its cached string"

                    Expect.equal firstItem.text firstText "an older client snapshot remains unchanged"
                    Expect.equal firstText chunk "the earlier revision remains independently readable"
                testCase "cursor validation on a streaming message checks length without flattening"
                <| fun _ ->
                    let chunk = String.replicate 64 "x"
                    let id = "stream:turn"
                    let initial = ClientState.create "/project" "main"

                    let addChunk (state: ClientSnapshot) =
                        ClientState.update
                            (ClientEvent.Received(Notification.Delta("main", "turn", false, chunk)))
                            state
                        |> fst

                    let first = addChunk initial

                    let entry =
                        { id = id
                          kind = TranscriptKind.Message
                          label = "Agent"
                          text = chunk
                          state = "streaming"
                          target = None
                          complete = false
                          expanded = true }

                    let cursor = { entryId = id; offset = 32 }

                    let reader =
                        TranscriptState().SetEntries([ entry ]).SetCursor(TranscriptPosition.Text cursor)

                    let first =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers = first.interaction.readers.Add("main", reader) } }

                    let changed = addChunk first
                    let reconciled = ClientPresentation.reconcileChanged first 80 24 changed

                    let textContent = reconciled.conversations["main"].items[id].textContent

                    match textContent with
                    | ClientText.Segmented(_, _, materialized) ->
                        Expect.isFalse
                            materialized.IsValueCreated
                            "validating the cursor does not flatten streamed text"
                    | ClientText.Complete _ -> failtest "stream content stays segmented"

                    Expect.equal
                        reconciled.interaction.readers["main"].Cursor
                        (Some(TranscriptPosition.Text cursor))
                        "a cursor within the new streamed source survives the update"

                    let header =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers =
                                        first.interaction.readers.Add(
                                            "main",
                                            reader.SetCursor(TranscriptPosition.Summary { entryId = id; offset = 0 })
                                        ) } }

                    let headerChanged =
                        addChunk header |> ClientPresentation.reconcileChanged header 80 24

                    match headerChanged.conversations["main"].items[id].textContent with
                    | ClientText.Segmented(_, _, materialized) ->
                        Expect.isFalse
                            materialized.IsValueCreated
                            "an ordinary header cursor validates identity without projecting its body"
                    | ClientText.Complete _ -> failtest "stream content stays segmented"
                testCase "stream selection validation preserves append ancestry without flattening each revision"
                <| fun _ ->
                    let id = "stream:turn"

                    let delta text state =
                        ClientState.update (ClientEvent.Received(Notification.Delta("main", "turn", false, text))) state
                        |> fst

                    let first =
                        ClientState.create "/project" "main" |> delta (String.replicate 4096 "x")

                    let first =
                        ClientPresentation.reconcileInteraction ClientPreferences.defaults 80 24 first

                    let selected =
                        first.interaction.readers["main"]
                            .Layout(80, 24)
                            .BeginSelection({ entryId = id; offset = 4080 })
                            .ExtendSelection({ entryId = id; offset = 4096 })

                    let mutable state =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers = first.interaction.readers.Add("main", selected) } }

                    for _ in 1..50 do
                        let previous = state
                        state <- delta "x" state |> ClientPresentation.reconcileChanged previous 80 24

                        match state.conversations["main"].items[id].textContent with
                        | ClientText.Segmented(_, _, text) ->
                            Expect.isFalse
                                text.IsValueCreated
                                "every unpresented append stays segmented, including a tail selection"
                        | _ -> failtest "expected stream segments"

                    Expect.equal
                        state.interaction.readers["main"].SelectedText
                        (String.replicate 16 "x")
                        "appending another grapheme does not enlarge the selected range"

                    Expect.equal selected.SelectedText (String.replicate 16 "x") "older reader remains unchanged"
                testCase "unpresented Unicode appends extend a selected grapheme and a later rewrite invalidates it"
                <| fun _ ->
                    let id = "stream:turn"

                    let delta text state =
                        ClientState.update (ClientEvent.Received(Notification.Delta("main", "turn", false, text))) state
                        |> fst

                    let first = ClientState.create "/project" "main" |> delta "A👩"

                    let first =
                        ClientPresentation.reconcileInteraction ClientPreferences.defaults 80 24 first

                    let selected =
                        first.interaction.readers["main"]
                            .Layout(80, 24)
                            .BeginSelection({ entryId = id; offset = 1 })
                            .ExtendSelection({ entryId = id; offset = 3 })

                    let first =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers = first.interaction.readers.Add("main", selected) } }

                    let append text previous =
                        delta text previous |> ClientPresentation.reconcileChanged previous 80 24

                    let extended = first |> append "\u200d" |> append "💻"

                    Expect.equal
                        extended.interaction.readers["main"].SelectedText
                        "👩‍💻"
                        "ZWJ completion belongs to the original selected grapheme"
                    // Repeat without reading the intermediate reader so the rewrite
                    // must validate the append proof, not only a presented source.
                    let pending = first |> append "\u200d" |> append "💻"

                    let replace text previous =
                        let view = previous.conversations["main"]

                        let changed =
                            { view.items[id] with
                                textContent = ClientText.ofString text }

                        { previous with
                            conversations =
                                previous.conversations.Add(
                                    "main",
                                    { view with
                                        items = view.items.Add(id, changed) }
                                ) }
                        |> ClientPresentation.reconcileChanged previous 80 24

                    let reverted = pending |> replace "A👩‍🔬" |> replace "A👩‍💻"

                    Expect.isNone
                        reverted.interaction.readers["main"].Selection
                        "rewriting a newly completed grapheme cannot revive the previous selection"
                testCase "hidden conversation unread follows source changes without comparing projections"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let conversation = initial.conversations["main"]
                    let payload = String.replicate 256 "x"

                    let ordinaryItems =
                        [ 1..5000 ]
                        |> List.map (fun index ->
                            let entry =
                                toolItem ("message:" + string index) "assistant" (int64 index) "complete" payload

                            entry.id, entry)
                        |> Map.ofList

                    let retained = toolItem "message:1" "assistant" 1L "complete" payload

                    let retainedText = ClientText.append payload (ClientText.ofString "")

                    let items =
                        ordinaryItems.Add(
                            "message:1",
                            { retained with
                                textContent = retainedText }
                        )

                    let populated =
                        { initial with
                            conversations = initial.conversations.Add("main", { conversation with items = items }) }

                    let visible =
                        ClientPresentation.reconcileInteraction ClientPreferences.defaults 80 24 populated

                    let isMaterialized state =
                        match state.conversations["main"].items["message:1"].textContent with
                        | ClientText.Segmented(_, _, materialized) -> materialized.IsValueCreated
                        | ClientText.Complete _ -> failtest "the test source stays segmented"

                    Expect.isFalse (isMaterialized visible) "creating a hidden-capable reader stays deferred"

                    let hidden =
                        { visible with
                            workView = ClientWorkView.Settings }
                        |> ClientPresentation.reconcileChanged visible 80 24

                    Expect.isFalse
                        (hidden.interaction.unreadConversations.Contains "main")
                        "reading clears prior unread"

                    let changed, _ =
                        ClientState.update
                            (ClientEvent.Received(Notification.Delta("main", "turn", false, "new streamed output")))
                            hidden

                    let reconciled = ClientPresentation.reconcileChanged hidden 80 24 changed

                    Expect.isTrue
                        (reconciled.interaction.unreadConversations.Contains "main")
                        "a hidden source change marks its conversation unread"

                    Expect.isFalse
                        (isMaterialized reconciled)
                        "hidden unread reconciliation does not project the 5000-item source"
                testCase "content reads follow their record and digest across replacement and out-of-order replies"
                <| fun _ ->
                    let oldDigest = String.replicate 64 "a"

                    let part digest : HistoryPart =
                        { kind = "reference"
                          text = None
                          digest = Some digest
                          media_type = Some "text/plain"
                          byte_length = Some 3L
                          preview = None }

                    for newRecord, newDigest in
                        [ "observation:new", oldDigest
                          "observation:new", String.replicate 64 "b"
                          "observation:old", String.replicate 64 "b" ] do
                        let oldItem =
                            { toolItem "call:tool" "tool" 10L "returned" "preview" with
                                record = Some "observation:old"
                                parts = [ part oldDigest ] }

                        let initial = ClientState.create "/project" "main"

                        let replace (item: ClientItem) (state: ClientSnapshot) =
                            { state with
                                conversations =
                                    state.conversations.Add(
                                        "main",
                                        { state.conversations["main"] with
                                            session = Some "session"
                                            items = Map.ofList [ item.id, item ] }
                                    ) }

                        let load state =
                            ClientState.update (ClientEvent.Act(ClientAction.LoadContentPart(oldItem.id, 0))) state

                        let request effects =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                                | _ -> None)

                        let reply id digest state =
                            ClientState.update
                                (ClientEvent.Received(
                                    HistoryResponseFixtures.notification (
                                        id,
                                        JsonSerializer.SerializeToElement
                                            {| digest = digest
                                               media_type = "text/plain"
                                               range_start = 0L
                                               range_end = 3L
                                               byte_length = 3L
                                               complete = true
                                               base64 = "YWJj" |}
                                    )
                                ))
                                state
                            |> fst

                        let readingOld, effects = initial |> replace oldItem |> load
                        let oldId, _ = request effects
                        let _, duplicate = load readingOld
                        Expect.isEmpty duplicate "the same source shares its pending read"

                        let updated =
                            replace
                                { oldItem with
                                    record = Some newRecord
                                    source = ClientItemSource.Record 20L
                                    parts = [ part newDigest ] }
                                readingOld

                        let afterOld = reply oldId oldDigest updated

                        Expect.isEmpty
                            afterOld.conversations["main"].items[oldItem.id].contentSlices
                            "stale bytes are discarded"

                        Expect.isFalse (afterOld.pending.ContainsKey oldId) "stale request is retired"

                        let readingNew, effects = load afterOld
                        let newId, body = request effects
                        Expect.equal (ClientJson.text "digest" body) newDigest "new read uses the current source"
                        Expect.equal (ClientJson.number "offset" body) 0L "replacement starts at zero"
                        let loaded = reply newId newDigest readingNew
                        let slice = loaded.conversations["main"].items[oldItem.id].contentSlices[0]
                        Expect.equal slice.digest newDigest "current content is retained"

                        if newRecord <> "observation:old" then
                            let concurrent, effects = load updated
                            let concurrentId, _ = request effects
                            let loaded = reply concurrentId newDigest concurrent
                            let afterLate = reply oldId oldDigest loaded

                            Expect.equal
                                afterLate.conversations["main"].items[oldItem.id].contentSlices[0].digest
                                newDigest
                                "late old response preserves the completed new read"
                testCase "failed output copy retires its intent before a later text view"
                <| fun _ ->
                    let item =
                        { toolItem "call:tool" "tool" 10L "returned" "preview" with
                            availability = Some "chunked"
                            metadata =
                                Some(
                                    JsonSerializer.SerializeToElement
                                        {| output_offset = 1
                                           output_length = 2 |}
                                ) }

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        session = Some "session"
                                        items = Map.ofList [ item.id, item ] }
                                ) }

                    let request effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    let copying, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopyItem(item.id, "output"))) initial

                    let failed, _ =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some(request effects)
                                      session = None
                                      text = "Read failed." }
                            ))
                            copying

                    Expect.isNone failed.pendingCopy "read failure retires the output copy intent"

                    let viewing, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.LoadRecordText(item.id, "text"))) failed

                    let loaded, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification (
                                    request effects,
                                    JsonSerializer.SerializeToElement
                                        {| entry = item.id
                                           field = "text"
                                           range_start = 0L
                                           range_end = 3L
                                           total_bytes = 3L
                                           complete = true
                                           text = "abc" |}
                                )
                            ))
                            viewing

                    Expect.isEmpty effects "viewing text does not resume the failed copy"

                    let _, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopyItem(item.id, "output"))) loaded

                    Expect.equal effects [ ClientEffect.Copy "bc" ] "explicit retry copies only the output"
                testCase "stale record text read cannot overwrite a newer tool CallObservation"
                <| fun _ ->
                    let oldItem =
                        { toolItem "call:tool" "tool" 10L "returned" "old preview" with
                            record = Some "observation:old"
                            availability = Some "chunked" }

                    let initial = ClientState.create "/project" "main"
                    let view = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { view with
                                        session = Some "session"
                                        items = Map.ofList [ oldItem.id, oldItem ] }
                                ) }

                    let request effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) when
                                ClientJson.text "view" body = "record_text"
                                ->
                                Some(id, body)
                            | _ -> None)

                    let reply id start finish total complete text state =
                        ClientState.update
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification (
                                    id,
                                    JsonSerializer.SerializeToElement
                                        {| entry = oldItem.id
                                           field = "text"
                                           range_start = start
                                           range_end = finish
                                           total_bytes = total
                                           complete = complete
                                           text = text |}
                                )
                            ))
                            state

                    let readingOld, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopyItem(oldItem.id, "text"))) initial

                    let oldId, oldBody = request effects

                    Expect.equal
                        (ClientJson.text "record" oldBody)
                        "observation:old"
                        "the first read targets the old CallObservation"

                    let partial, effects = reply oldId 0L 4L 9L false "old " readingOld
                    let oldContinuationId, _ = request effects

                    let newItem =
                        { oldItem with
                            textContent = ClientText.ofString "new preview"
                            source = ClientItemSource.Record 20L
                            record = Some "observation:new" }

                    let newView = partial.conversations["main"]

                    let updated =
                        { partial with
                            conversations =
                                partial.conversations.Add(
                                    "main",
                                    { newView with
                                        items = newView.items.Add(newItem.id, newItem) }
                                ) }

                    let readingNew, effects =
                        ClientState.update (ClientEvent.Act(ClientAction.CopyItem(newItem.id, "text"))) updated

                    let newId, newBody = request effects

                    Expect.equal
                        (ClientJson.text "record" newBody)
                        "observation:new"
                        "old read does not block the new one"

                    Expect.equal (ClientJson.number "offset" newBody) 0L "new CallObservation starts at byte zero"

                    let afterOld, oldEffects = reply oldContinuationId 4L 9L 9L true "exact" readingNew
                    Expect.isEmpty oldEffects "stale CallObservation produces no copy"
                    Expect.equal afterOld.pendingCopy readingNew.pendingCopy "old response leaves the new copy pending"

                    Expect.equal
                        afterOld.conversations["main"].items[newItem.id].text
                        "new preview"
                        "old text is ignored"

                    let completed, copyEffects = reply newId 0L 9L 9L true "new exact" afterOld

                    Expect.equal
                        copyEffects
                        [ ClientEffect.Copy "new exact" ]
                        "new CallObservation copies its own exact text"

                    Expect.equal
                        completed.conversations["main"].items[newItem.id].text
                        "new exact"
                        "new result is retained"

                    Expect.isNone completed.pendingCopy "completed copy intent is retired" ] ]
