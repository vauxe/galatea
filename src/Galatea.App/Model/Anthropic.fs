namespace Galatea.App

open System
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module Anthropic =

    open ModelCommon

    let private anthropicToolResultContent (blobs: BlobStore) (o: ToolOutcome) : Task<obj> =
        task {
            match o with
            | Refused(refusal: ToolRefusal) -> return box ("refused — " + ToolOutcome.refusalText refusal)
            | Uncertain uncertainty -> return box (ModelCommon.outcomeWireText (Uncertain uncertainty))
            | Returned returned when
                returned.content
                |> List.exists (function
                    | Image _ -> true
                    | _ -> false)
                ->
                let! chunks =
                    returned.content
                    |> List.map (fun b ->
                        task {
                            match b with
                            | Text x -> return [| box {| ``type`` = "text"; text = x |} |]
                            | Referenced reference ->
                                return
                                    [| box
                                           {| ``type`` = "text"
                                              text = ContentRef.render reference |} |]
                            | Image im ->
                                let! native = anthropicImg blobs im

                                return
                                    [| box
                                           {| ``type`` = "text"
                                              text = imageMarker im |}
                                       native |]
                        })
                    |> List.toArray
                    |> Task.WhenAll

                return box (Array.concat chunks)
            | Returned returned -> return box (Format.partsText returned.content)
        }

    let anthropicMessages (blobs: BlobStore) (binding: string) (recent: Message list) : Task<obj list> =
        task {
            let partOf = partContent nativeText (anthropicImg blobs)
            let entries = Collections.Generic.List<string * bool * obj[]>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    let blocks = Collections.Generic.List<obj>()

                    for artifact in replayArtifact binding t do
                        blocks.Add artifact

                    for part in t.content do
                        match part with
                        | MessagePart.Content content ->
                            let! rendered = partOf content

                            for block in rendered do
                                blocks.Add block
                        | MessagePart.ToolCall(id, contract, ToolArgs args) ->
                            let (ToolName name) = contract.name

                            blocks.Add(
                                box
                                    {| ``type`` = "tool_use"
                                       id = wireId id
                                       name = name
                                       input = argsObj args |}
                            )
                        | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result"

                    entries.Add("assistant", false, blocks.ToArray())
                | Tool ->
                    let trs = Collections.Generic.List<obj>()

                    for id, o in resultsOf t.content do
                        let! content = anthropicToolResultContent blobs o

                        trs.Add(
                            box
                                {| ``type`` = "tool_result"
                                   tool_use_id = wireId id
                                   content = content |}
                        )

                    entries.Add("user", true, trs.ToArray())
                | User _ ->
                    let! parts = contentOf t.content |> List.map partOf |> List.toArray |> Task.WhenAll
                    entries.Add("user", false, Array.concat parts)

            let groups =
                ([], List.ofSeq entries)
                ||> List.fold (fun acc (role, isTr, content) ->
                    match acc with
                    | (pr, items) :: rest when pr = role -> (pr, (isTr, content) :: items) :: rest
                    | _ -> (role, [ (isTr, content) ]) :: acc)
                |> List.rev
                |> List.map (fun (role, items) -> role, List.rev items)

            return
                groups
                |> List.map (fun (role, items) ->
                    let content =
                        if role = "assistant" then
                            items |> List.collect (fun (_, c) -> List.ofArray c) |> List.toArray
                        else
                            let toolContent =
                                items |> List.filter fst |> List.collect (fun (_, c) -> List.ofArray c)

                            let otherContent =
                                items |> List.filter (fst >> not) |> List.collect (fun (_, c) -> List.ofArray c)

                            toolContent @ otherContent |> List.toArray

                    box {| role = role; content = content |})
        }

    let anthropicTools (catalog: ToolCatalogView) : obj[] =
        catalog.tools
        |> List.map (fun (s: ToolDefinition) ->
            let (ToolName n) = s.tool in

            box
                {| name = n
                   description = s.description
                   input_schema = schemaObj s |})
        |> List.toArray

    let anthropicStreamReply
        (stream: string -> unit)
        (reportUsage: string -> unit)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (ct: Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable usageIn, usageOut = 0, 0
            let mutable cacheRead, cacheWrite = 0, 0
            let mutable completed = false
            let mutable sawMessageDelta = false
            let mutable termination = None
            let mutable failure = None

            let contentBlocks =
                Collections.Generic.SortedDictionary<int, string * string ref * string ref * StringBuilder * string ref>()

            let ensure idx kind name id =
                match contentBlocks.TryGetValue idx with
                | true, e -> e
                | _ ->
                    let e = kind, ref name, ref id, StringBuilder(), ref "" in
                    contentBlocks.[idx] <- e
                    e

            let onData (payload: string) =
                use d = JsonDocument.Parse payload
                let root = d.RootElement

                let idx =
                    match tryProp root "index" with
                    | Some v when v.ValueKind = JsonValueKind.Number -> v.GetInt32()
                    | _ -> 0

                match strProp root "type" "" with
                | "message_start" ->
                    match tryProp root "message" |> Option.bind (fun m -> tryProp m "usage") with
                    | Some u ->
                        usageIn <- intProp u "input_tokens"
                        cacheRead <- intProp u "cache_read_input_tokens"
                        cacheWrite <- intProp u "cache_creation_input_tokens"
                    | None -> ()
                | "message_delta" ->
                    sawMessageDelta <- true

                    match tryProp root "usage" with
                    | Some u -> usageOut <- intProp u "output_tokens"
                    | None -> ()

                    match tryProp root "delta" |> Option.bind (fun dl -> tryProp dl "stop_reason") with
                    | Some sr when sr.ValueKind = JsonValueKind.String ->
                        match sr.GetString() with
                        | "end_turn"
                        | "tool_use"
                        | "stop_sequence" -> termination <- Some ModelTermination.Complete
                        | "max_tokens" -> termination <- Some ModelTermination.OutputLimit
                        | "refusal" -> failure <- Some "the model declined this request (classifier refusal)"
                        | reason -> failure <- Some("unsupported Anthropic stop_reason: " + reason)
                    | _ -> ()
                | "content_block_start" ->
                    match tryProp root "content_block" with
                    | Some cb ->
                        let _, _, _, acc, _ =
                            ensure idx (strProp cb "type" "") (strProp cb "name" "") (strProp cb "id" "")

                        if strProp cb "type" "" = "tool_use" && strProp cb "name" "" = "" then
                            failure <- Some "anthropic tool_use block missing name"

                        if strProp cb "type" "" = "redacted_thinking" then
                            acc.Append(strProp cb "data" "") |> ignore
                    | None -> ()
                | "content_block_delta" ->
                    match tryProp root "delta" with
                    | Some delta ->
                        let current =
                            match contentBlocks.TryGetValue idx with
                            | true, e -> Some e
                            | _ -> None

                        let _, _, _, acc, sg = ensure idx "" "" ""

                        match strProp delta "type" "" with
                        | "text_delta" ->
                            match current with
                            | Some(k, _, _, acc, _) when k = "text" ->
                                let t = strProp delta "text" "" in
                                acc.Append t |> ignore
                                stream t
                            | _ -> failure <- Some "anthropic text delta without text block"
                        | "thinking_delta" -> acc.Append(strProp delta "thinking" "") |> ignore
                        | "input_json_delta" ->
                            match current with
                            | Some(k, _, _, _, _) when k = "tool_use" ->
                                acc.Append(strProp delta "partial_json" "") |> ignore
                            | _ -> failure <- Some "anthropic tool args delta without tool_use block"
                        | "signature_delta" -> sg.Value <- sg.Value + strProp delta "signature" ""
                        | _ -> ()
                    | None -> ()
                | "message_stop" -> completed <- true
                | "error" ->
                    let why =
                        match tryProp root "error" |> Option.bind (fun e -> tryProp e "message") with
                        | Some m when m.ValueKind = JsonValueKind.String -> m.GetString()
                        | _ -> "stream error"

                    failure <- Some why
                | _ -> ()

            do! readSse url headers body false onData ct

            match failure with
            | Some why -> return failwithf "anthropic stream failed: %s" why
            | None when not completed -> return failwith "anthropic stream ended before message_stop"
            | None when not sawMessageDelta -> return failwith "anthropic stream ended before message_delta"
            | None when termination.IsNone -> return failwith "anthropic stream ended without a stop_reason"
            | None ->
                if usageIn > 0 || usageOut > 0 || cacheRead > 0 || cacheWrite > 0 then
                    let cache =
                        (if cacheRead > 0 then
                             sprintf " cache_read=%d" cacheRead
                         else
                             "")
                        + if cacheWrite > 0 then
                              sprintf " cache_write=%d" cacheWrite
                          else
                              ""

                    reportUsage (sprintf "in=%d out=%d%s" usageIn usageOut cache)

                let parts =
                    [ for kv in contentBlocks do
                          let k, n, _, acc, _ = kv.Value in

                          match k with
                          | "text" when acc.Length > 0 -> yield ModelContent(Text(acc.ToString()))
                          | "tool_use" when n.Value <> "" ->
                              yield
                                  ModelToolCall
                                      { tool = ToolName n.Value
                                        args = ToolArgs(let a = acc.ToString() in if a = "" then "{}" else a) }
                          | _ -> () ]

                let thinkingEntries =
                    [ for kv in contentBlocks do
                          let k, _, _, acc, sg = kv.Value

                          match k with
                          | "thinking" ->
                              yield
                                  sprintf
                                      "{\"type\":\"thinking\",\"thinking\":%s,\"signature\":%s}"
                                      (JsonSerializer.Serialize(acc.ToString()))
                                      (JsonSerializer.Serialize sg.Value)
                          | "redacted_thinking" ->
                              yield
                                  sprintf
                                      "{\"type\":\"redacted_thinking\",\"data\":%s}"
                                      (JsonSerializer.Serialize(acc.ToString()))
                          | _ -> () ]

                return
                    { parts = parts
                      artifact =
                        match thinkingEntries with
                        | [] -> None
                        | xs -> Some("[" + String.concat "," xs + "]")
                      termination = termination.Value }
        }

    let private cacheLastContentBlock (msgs: obj list) : obj list =
        match List.rev msgs with
        | last :: rest ->
            let augmented =
                try
                    use d = JsonDocument.Parse(Json.serialize last)
                    let root = d.RootElement
                    let content = arrProp root "content" |> List.toArray

                    if content.Length = 0 then
                        last
                    else
                        let i = content.Length - 1

                        let contentBlocks =
                            content
                            |> Array.mapi (fun j (el: JsonElement) ->
                                if j <> i then
                                    box (el.Clone())
                                else
                                    match strProp el "type" "" with
                                    | "thinking"
                                    | "redacted_thinking" -> box (el.Clone())
                                    | _ ->
                                        let m = Collections.Generic.Dictionary<string, obj>()

                                        for p in el.EnumerateObject() do
                                            m.[p.Name] <- box (p.Value.Clone())

                                        m.["cache_control"] <- box {| ``type`` = "ephemeral" |}
                                        box m)

                        box
                            {| role = strProp root "role" ""
                               content = contentBlocks |}
                with _ ->
                    last

            List.rev (augmented :: rest)
        | [] -> msgs

    let anthropicBody
        (model: string)
        (system: string)
        (msgs: obj list)
        (tools: obj[])
        (maxTokens: int)
        (cacheSystem: bool)
        (reasoningEffort: string option)
        : string =
        let msgs = if cacheSystem then cacheLastContentBlock msgs else msgs

        let systemVal: obj =
            if cacheSystem then
                box
                    [| box
                           {| ``type`` = "text"
                              text = system
                              cache_control = {| ``type`` = "ephemeral" |} |} |]
            else
                box system

        [ "model", box model
          "max_tokens", box maxTokens
          "stream", box true
          "messages", box (List.toArray msgs) ]
        @ (if system <> "" then [ "system", systemVal ] else [])
        @ (match reasoningEffort with
           | Some effort ->
               [ "thinking",
                 box
                     {| ``type`` = "adaptive"
                        display = "summarized" |}
                 "output_config", box {| effort = effort |} ]
           | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools ] else [])
        |> Map.ofList
        |> Json.serialize

    let isOfficialAnthropic (baseUrl: string) : bool =
        match Uri.TryCreate(baseUrl, UriKind.Absolute) with
        | true, u ->
            u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase)
            || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
        | _ -> false

    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        [ if isOfficialAnthropic baseUrl then
              "x-api-key", key
          else
              "Authorization", "Bearer " + key
          "anthropic-version", "2023-06-01" ]

    let create
        (model: string)
        (baseUrl: string)
        (key: unit -> string)
        (blobs: BlobStore)
        (maxTokens: int)
        (reasoningEffort: string option)
        (stream: string -> unit)
        (reportUsage: string -> unit)
        : ModelClient =
        let cacheSystem = isOfficialAnthropic baseUrl

        { binding = fun () -> modelBinding "anthropic" model baseUrl (key ())
          respond =
            fun prompt ct ->
                task {
                    do! validatePromptBlobs blobs prompt
                    let k = key ()
                    let binding = artifactBinding "anthropic" model baseUrl k
                    let! msgs = anthropicMessages blobs binding prompt.recent

                    let body =
                        anthropicBody
                            model
                            (renderSystem prompt)
                            msgs
                            (anthropicTools prompt.catalog)
                            maxTokens
                            cacheSystem
                            reasoningEffort

                    let! reply =
                        anthropicStreamReply
                            stream
                            reportUsage
                            (baseUrl.TrimEnd '/' + "/v1/messages")
                            (anthropicAuth baseUrl k)
                            body
                            ct

                    return envelopeArtifact binding reply
                } }
