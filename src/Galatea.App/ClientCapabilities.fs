namespace Galatea.App

open System
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

/// Observes the activated host catalog. Inspection never performs discovery or execution.
module ClientCapabilities =
    type Entry =
        { id: string
          kind: string
          name: string
          description: string
          source: string option
          contract_key: string option
          selected: bool option
          available: bool option
          activation: string option
          reason: string option
          shortened: bool }

    type Catalog =
        { sources: Entry list
          toolSources: Map<string, string>
          version: string }

    let private hash value =
        JsonSerializer.SerializeToUtf8Bytes value
        |> ContentDigest.compute
        |> ContentDigest.toText

    // Endpoints identify sources, never their credentials, query strings, or fragments.
    let private sanitize (value: string) =
        Regex.Replace(
            value,
            @"[a-zA-Z][a-zA-Z0-9+.-]*://[^\s]+",
            MatchEvaluator(fun matched ->
                match Uri.TryCreate(matched.Value, UriKind.Absolute) with
                | true, uri when not (isNull uri) ->
                    let builder = UriBuilder(uri |> Option.ofObj |> Option.get)
                    builder.UserName <- ""
                    builder.Password <- ""
                    builder.Query <- ""
                    builder.Fragment <- ""
                    builder.Uri.AbsoluteUri
                | _ -> "[source unavailable]")
        )

    let private bounded (entry: Entry) =
        let shorten maximum value =
            sanitize value |> ContentPreview.text maximum

        let value =
            { entry with
                name = shorten 256L entry.name
                description = shorten 2048L entry.description
                source = entry.source |> Option.map (shorten 1024L)
                reason = entry.reason |> Option.map (shorten 1024L) }

        { value with
            shortened = entry.shortened || value <> entry }

    let private source kind id name description origin activation reason =
        { id = kind + ":" + id
          kind = kind
          name = name
          description = description
          source = origin
          contract_key = None
          selected = None
          available = None
          activation = Some activation
          reason = reason
          shortened = false }

    let catalog (skills: SkillActivation) (plugins: PluginActivation) (mounts: (McpMountOptions * MountedTools) list) =
        let sources =
            [ for skill in skills.catalog do
                  yield source "skill" skill.name skill.name skill.description (Some skill.source) "activated" None
              for notice in skills.notices do
                  yield
                      source
                          "skill"
                          ("notice:" + hash notice)
                          "Skill activation notice"
                          ""
                          (Some notice.source)
                          "notice"
                          (Some notice.reason)
              for notice in plugins.notices do
                  yield
                      source
                          "skill"
                          ("plugin-notice:" + hash notice)
                          (notice.selection + "/" + notice.subject)
                          "Plugin component activation notice"
                          (Some notice.selection)
                          "notice"
                          (Some notice.reason)
              for options, _ in mounts do
                  let origin =
                      match options.transport with
                      | McpMountTransport.Http(_, url) -> sanitize url
                      | McpMountTransport.Stdio(_, command, _) -> command

                  yield
                      source
                          "mcp"
                          options.prefix
                          options.prefix
                          "Activated MCP mount; current network health is not checked."
                          (Some origin)
                          "activated"
                          None ]

        { sources = sources |> List.map bounded
          toolSources =
            [ for options, mount in mounts do
                  for tool in mount.registrations do
                      yield tool.declaration.contractKey, "mcp:" + options.prefix ]
            |> Map.ofList
          version =
            hash (
                skills.catalog,
                sources,
                mounts |> List.map (fst >> McpTools.mountIdentity),
                plugins.plugins
                |> List.map (fun plugin -> plugin.selection, plugin.name, ContentDigest.toText plugin.manifestDigest)
            ) }

    let handle
        (store: Store)
        (tools: ToolAdapter list)
        (catalog: Catalog)
        (principal: string)
        (channel: string)
        isOperator
        (request: JsonElement)
        =
        try
            if not isOperator then
                invalidOp "Capabilities require a local operator."

            let optional name =
                match request.TryGetProperty(name: string) with
                | true, value when value.ValueKind <> JsonValueKind.Null -> Some value
                | _ -> None

            let text name =
                optional name |> Option.bind (fun value -> value.GetString() |> Option.ofObj)

            let target =
                text "session_id"
                |> Option.defaultWith (fun () -> invalidOp "Capability inspection requires session_id.")
                |> SessionId.tryParse
                |> Result.defaultWith (fun _ -> invalidOp "Session identity is invalid.")

            let session =
                store.Session target
                |> Result.defaultWith invalidOp
                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

            let query = text "query" |> Option.defaultValue ""

            if query.Length > 256 then
                invalidOp "Capability search is too long."

            let pageSize =
                optional "page_size" |> Option.map _.GetInt32() |> Option.defaultValue 30

            if pageSize < 1 || pageSize > 100 then
                invalidOp "Capability page size must be between 1 and 100."

            let binding: BindingSnapshot =
                { model = session.binding.model
                  reasoning_effort = session.binding.reasoningEffort
                  workdir = session.binding.workingDirectory
                  tools = Set.toList session.binding.tools
                  read_scope = session.binding.readScope
                  write_scope = session.binding.writeScope }

            let entries =
                [ for tool in tools do
                      let selected = Set.contains tool.declaration.name session.binding.tools
                      let available = ToolAdapter.available session.binding tool

                      yield
                          { id = "tool:" + tool.declaration.contractKey
                            kind = "tool"
                            name = tool.declaration.name
                            description = tool.declaration.description
                            source =
                              catalog.toolSources
                              |> Map.tryFind tool.declaration.contractKey
                              |> Option.orElse (Some "Galatea")
                            contract_key = Some tool.declaration.contractKey
                            selected = Some selected
                            available = Some available
                            activation = None
                            reason =
                              if not selected then
                                  Some "Not selected by this Session binding."
                              elif not available then
                                  Some "Host availability check did not pass; a detailed reason is unavailable."
                              else
                                  None
                            shortened = false }
                  for name in session.binding.tools do
                      if tools |> List.exists (fun tool -> tool.declaration.name = name) |> not then
                          yield
                              { source
                                    "tool"
                                    ("missing:" + name)
                                    name
                                    ""
                                    None
                                    "unavailable"
                                    (Some "No activated tool contract is registered.") with
                                  selected = Some true
                                  available = Some false }
                  yield! catalog.sources ]
                |> List.sortBy (fun entry -> entry.kind, entry.name, entry.id)

            let version = hash (binding, catalog.version, entries)
            let identity = hash (principal, channel, target |> SessionId.toText, version, query)

            let offset =
                match text "cursor" with
                | None -> 0
                | Some cursor ->
                    if cursor.Length > 2048 then
                        invalidOp "Capability cursor is too large."

                    use decoded = JsonDocument.Parse(Convert.FromBase64String cursor)
                    let cursor = decoded.RootElement
                    let offset = cursor.GetProperty("offset").GetInt32()

                    if cursor.GetProperty("identity").GetString() <> identity || offset < 0 then
                        invalidOp "Capabilities changed or cursor does not match; refresh the list."

                    offset

            let matching =
                entries
                |> List.filter (fun entry ->
                    [ entry.name; entry.description; entry.source |> Option.defaultValue "" ]
                    |> List.exists (fun value -> value.Contains(query, StringComparison.OrdinalIgnoreCase)))

            if offset > matching.Length then
                invalidOp "Capability cursor exceeds the result set."

            let mutable page =
                matching |> List.skip offset |> List.truncate pageSize |> List.map bounded

            let output () =
                JsonSerializer.SerializeToElement
                    {| session_id = SessionId.toText target
                       version = version
                       binding = binding
                       entries = page
                       cursor =
                        if offset + page.Length < matching.Length then
                            Some(
                                JsonSerializer.SerializeToUtf8Bytes
                                    {| identity = identity
                                       offset = offset + page.Length |}
                                |> Convert.ToBase64String
                            )
                        else
                            None |}

            let mutable result = output ()

            while Utf8.byteCount (result.GetRawText()) > 524_288 && page.Length > 1 do
                page <- page |> List.take (page.Length - 1)
                result <- output ()

            if Utf8.byteCount (result.GetRawText()) > 524_288 then
                invalidOp "Capability binding or entry exceeds the inspection output limit."

            Ok result
        with failure ->
            Error failure.Message
