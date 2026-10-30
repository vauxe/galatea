namespace Galatea.App

open System
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol
open ResultWorkflow

/// Observes the activated host catalog. Inspection never performs discovery or execution.
module ClientCapabilities =
    type Catalog =
        { sources: CapabilityEntry list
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

    let private bounded (entry: CapabilityEntry) =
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

    let private source (kind: CapabilityKind) id name description origin activation reason =
        { id = kind.key + ":" + id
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

    let catalog
        (skills: SkillActivation)
        (plugins: PluginActivation)
        (mounts: (McpMountOptions * MountedTools) list)
        (unavailable: (McpMountOptions * string) list)
        =
        let sources =
            [ for skill in skills.catalog do
                  yield
                      source
                          CapabilityKind.Skill
                          skill.name
                          skill.name
                          skill.description
                          (Some skill.source)
                          ActivationState.Activated
                          None
              for notice in skills.notices do
                  yield
                      source
                          CapabilityKind.Skill
                          ("notice:" + hash notice)
                          "Skill activation notice"
                          ""
                          (Some notice.source)
                          ActivationState.Notice
                          (Some notice.reason)
              for notice in plugins.notices do
                  yield
                      source
                          CapabilityKind.Skill
                          ("plugin-notice:" + hash notice)
                          (notice.selection + "/" + notice.subject)
                          "Plugin component activation notice"
                          (Some notice.selection)
                          ActivationState.Notice
                          (Some notice.reason)
              for options, _ in mounts do
                  let origin =
                      match options.transport with
                      | McpMountTransport.Http(_, url) -> sanitize url
                      | McpMountTransport.Stdio(_, command, _) -> command

                  yield
                      source
                          CapabilityKind.Mcp
                          options.prefix
                          options.prefix
                          "Activated MCP mount; current network health is not checked."
                          (Some origin)
                          ActivationState.Activated
                          None
              for options, reason in unavailable do
                  yield
                      source
                          CapabilityKind.Mcp
                          options.prefix
                          options.prefix
                          "MCP mount is unavailable."
                          None
                          ActivationState.Unavailable
                          (Some reason) ]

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

    let handle (store: Store) (tools: ToolAdapter list) (catalog: Catalog) (request: CapabilityQuery) =
        result {
            let! target =
                request.session_id
                |> SessionId.tryParse
                |> Result.mapError (fun _ -> "Session identity is invalid.")

            let! retained = store.Session target
            let! session = retained |> ofOption "Session is unavailable."

            let query = request.query

            do! check (query.Length <= 256) "Capability search is too long."

            let pageSize = request.page_size

            do! check (pageSize >= 1 && pageSize <= 100) "Capability page size must be between 1 and 100."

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
                      let available = ToolAdapter.available session tool

                      yield
                          { id = "tool:" + tool.declaration.contractKey
                            kind = CapabilityKind.Tool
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
                                    CapabilityKind.Tool
                                    ("missing:" + name)
                                    name
                                    ""
                                    None
                                    ActivationState.Unavailable
                                    (Some "No activated tool contract is registered.") with
                                  selected = Some true
                                  available = Some false }
                  yield! catalog.sources ]
                |> List.sortBy (fun entry -> entry.kind, entry.name, entry.id)

            let version = hash (binding, catalog.version, entries)
            let identity = hash (target |> SessionId.toText, version, query)

            let! offset =
                match request.cursor with
                | None -> Ok 0
                | Some cursor ->
                    result {
                        let! storedIdentity, offset =
                            JsonCursor.decode
                                2048
                                "Capability"
                                (fun root ->
                                    JsonValue.stringField root "identity",
                                    JsonValue.requiredField root "offset" |> JsonValue.asInt32)
                                cursor

                        do!
                            check
                                (storedIdentity = identity && offset >= 0)
                                "Capabilities changed or cursor does not match; refresh the list."

                        return offset
                    }

            let matching =
                entries
                |> List.filter (fun entry ->
                    [ entry.name; entry.description; entry.source |> Option.defaultValue "" ]
                    |> List.exists (fun value -> value.Contains(query, StringComparison.OrdinalIgnoreCase)))

            do! check (offset <= matching.Length) "Capability cursor exceeds the result set."

            let mutable page =
                matching |> List.skip offset |> List.truncate pageSize |> List.map bounded

            let output () =
                let response: CapabilityPage =
                    { session_id = SessionId.toText target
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
                            None }

                response

            let mutable result = output ()

            while int64 (JsonSerializer.SerializeToUtf8Bytes(result).Length) > 524_288
                  && page.Length > 1 do
                page <- page |> List.take (page.Length - 1)
                result <- output ()

            do!
                check
                    (int64 (JsonSerializer.SerializeToUtf8Bytes(result).Length) <= 524_288)
                    "Capability binding or entry exceeds the inspection output limit."

            return result
        }
