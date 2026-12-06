module internal Galatea.Agent.HostDiscoveryTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

module J = JsonOutput

let discoveryTests =
    let adapter server name description =
        let tool =
            tool name ToolKind.External Timeout.InfiniteTimeSpan (fun _ _ -> returned name)

        { tool with
            source = ToolSource.External(server, server)
            target = fun _ _ -> Ok Target.Nothing
            spec =
                { tool.spec with
                    description = description
                    schema = """{"type":"object","properties":{"path":{"type":"string"}}}"""
                }
        }

    let catalog =
        [
            adapter "github" "issue" "lookup ticket"
            adapter "github" "issue_labels" "list labels"
            adapter "github" "describe" "issue lookup"
            adapter "slack" "excluded" "issue lookup"
        ]
        @ [ for i in 1..9 -> adapter "slack" $"channel_%02d{i}" "chat" ]

    let selected =
        catalog |> List.map _.spec.name |> Set.ofList |> Set.remove "excluded"

    let rule name = { tool = name; pattern = None }
    let search id args = call id BuiltInTool.ToolSearch args

    [
        testCase "discovery rejects malformed arguments and bounds exact names"
        <| fun () ->
            for invalid in
                [
                    "{}"
                    "[]"
                    """{"query":"  "}"""
                    """{"names":[]}"""
                    """{"query":1}"""
                    """{"query":"ok","names":null}"""
                    """{"names":["a",5]}"""
                    """{"names":"a"}"""
                    """{"query":"a","query":"b"}"""
                    """{"query":"ok","extra":false}"""
                    J.objectText [ "names", J.items J.text (List.replicate 21 "x") ]
                ]
                @ [
                    for limit in [ "0"; "21"; "2.5"; "null"; "\"3\"" ] -> """{"query":"ok","limit":""" + limit + "}"
                ] do
                Expect.isError (ToolSearch.parse invalid) invalid

            Expect.isOk
                (ToolSearch.parse (
                    J.objectText [ "limit", J.number 20L; "names", J.items J.text (List.replicate 20 "x") ]
                ))
                "both upper bounds"

        testCase "discovery bounds UTF-8 bytes and ranks at most sixteen distinct case-insensitive terms"
        <| fun () ->
            let parse q =
                ToolSearch.parse (J.objectText [ "query", J.text q ])

            Expect.isOk (parse (String('é', 256))) "512 encoded bytes"

            Expect.equal
                (parse (String('é', 256) + "a"))
                (Error "tool_search query exceeds 512 UTF-8 bytes.")
                "513 encoded bytes"

            let terms, _, _ =
                parse ("issue ISSUE " + ([ 1..20 ] |> List.map string |> String.concat " "))
                |> Result.defaultWith failtest

            Expect.equal
                (Array.toList terms)
                ("issue" :: ([ 1..15 ] |> List.map string))
                "duplicates do not consume distinct term budget"

        testCaseTask "another scheduler operation can rewind the branch while tool_search ranks its candidates"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = fun () -> ToolSnapshot.defaults catalog
                        })

                let runtime =
                    SessionCoordinator (function
                        | Event.SessionFault(_, message) -> failtest message
                        | _ -> ())

                let root =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            tools = selected
                        }

                let append text =
                    (f.store.Append(root.id, MessageBody.Notice text, f.config.clock ())).message.id

                let before, origin = append "before", append "tool turn"
                let ranking = signal ()
                use release = new ManualResetEventSlim(false)
                let mutable checks = 0

                let checkpoint () =
                    // The second checkpoint is inside candidate scoring, after parse and snapshot.
                    if Interlocked.Increment(&checks) = 2 then
                        ranking.SetResult()

                        if not (release.Wait(within)) then
                            failtest "ranker never released the scheduling gate"

                let search =
                    dedicated (fun () ->
                        HostBuiltIns.search
                            runtime
                            f.store
                            (ToolCatalog(f.config))
                            (Some 0)
                            root.id
                            origin
                            """{"query":"issue"}"""
                            checkpoint)

                try
                    do! ranking.Task.WaitAsync within

                    let rewind =
                        Task.Run(fun () -> runtime.Run(fun () -> f.store.MoveHead(root.id, Some before) |> ignore))

                    do! rewind.WaitAsync within
                finally
                    release.Set()

                let! result = search
                Expect.equal result Outcome.Cancelled "commit rechecks the issuing branch after ranking"
                Expect.isEmpty (f.store.Session root.id).Value.activatedTools "no stale activation"
            }

        testCaseTask "disabled, below and exactly at threshold expose schemas and refuse discovery"
        <| fun () ->
            task {
                for threshold, count in [ None, 12; Some 10, 9; Some 10, 10 ] do
                    let tools = catalog |> List.take count

                    use f =
                        fixture (fun c ->
                            { c with
                                deferredMcpThreshold = threshold
                                toolSnapshot = fun () -> ToolSnapshot.defaults tools
                            })

                    let names = tools |> List.map _.spec.name |> Set.ofList

                    let s =
                        createdIn
                            f
                            { settings PermissionMode.Bypass with
                                tools = names.Add BuiltInTool.ToolSearch
                            }

                    f.model.Reply(fun _ -> turn "" [ search "refused" """{"query":"issue"}""" ])
                    f.model.Reply(fun _ -> turn "done" [])
                    send f s.id "discover"
                    do! settle f

                    Expect.equal
                        (f.model.Requests.Head.tools |> List.map _.name |> Set.ofList)
                        names
                        "all selected schemas offered directly"

                    Expect.equal
                        (outcomeOf f s "refused")
                        (Outcome.Denied ToolSearch.unavailable)
                        "availability checked independently of settings"
            }

        testCaseTask "deferred MCP schemas follow activation across requests, compaction, restart and catalog reload"
        <| fun () ->
            task {
                let mutable adapters = catalog
                let mutable prefix = "original"
                let local = tool "local" ToolKind.Read TimeSpan.Zero (fun _ _ -> returned "local")

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = fun () -> ToolSnapshot.defaults (local :: adapters)
                            instructions =
                                fun key ->
                                    if key.offeredTools.Contains BuiltInTool.ToolSearch then
                                        prefix + " search"
                                    else
                                        prefix
                            rules =
                                fun () ->
                                    { Permissions.empty with
                                        deny = [ rule "channel_09" ]
                                    }
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            tools = selected.Add "local"
                        }

                let preview () = f.host.PreviewRequest(s.id).Value

                let specs (request: ModelRequest) =
                    request.tools |> List.map (fun spec -> spec.name, spec) |> Map.ofList

                let first = preview ()
                let discovery = (specs first.request)[BuiltInTool.ToolSearch]

                Expect.equal
                    (first.request.tools |> List.map _.name)
                    [ "local"; BuiltInTool.ToolSearch ]
                    "initial disclosure"

                Expect.equal
                    discovery.description
                    (ToolSearch.spec.description + " Deferred MCP servers: github (3), slack (9).")
                    "stable server inventory"

                Expect.equal (f.host.ContextBreakdown(s.id).Value.mcpToolsTokens) 0L "no external schemas charged"

                Expect.contains
                    (f.host.UnavailableBuiltInTools s)
                    BuiltInTool.ToolSearch
                    "internal discovery stays out of the checklist"

                f.model.Reply(fun _ ->
                    prefix <- "changed"

                    turn
                        ""
                        [
                            call "permitted" "channel_03" "{}"
                            call "denied" "channel_09" "{}"
                            search "keyword" """{"query":"  GiTHub\tISSUE ","limit":2}"""
                        ])

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            search
                                "named"
                                """{"names":["describe","excluded","absent","issue","describe"],"query":"channel","limit":3}"""
                            search "parallel" """{"names":["channel_05"]}"""
                        ])

                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "discover"
                do! settle f

                Expect.equal
                    (outcomeOf f s "permitted")
                    (Outcome.Returned [ Part.Text "channel_03" ])
                    "permitted direct call"

                Expect.equal
                    (outcomeOf f s "denied")
                    (Outcome.Denied "A deny rule blocks channel_09.")
                    "direct call still checks policy"

                let result id =
                    match outcomeOf f s id with
                    | Outcome.Returned [ Part.Text json ] -> System.Text.Json.JsonElement.Parse json
                    | other -> failtestf "Expected an inline discovery result for %s, got %O" id other

                let loaded (result: System.Text.Json.JsonElement) =
                    [
                        for row in result.GetProperty("loaded").EnumerateArray() ->
                            row.GetProperty("name").GetString() |> nonNull,
                            row.GetProperty("already_loaded").GetBoolean()
                    ]

                let keyword = result "keyword"

                Expect.equal
                    (loaded keyword)
                    [ "issue", false; "issue_labels", false ]
                    "name matches precede description-only hits"

                Expect.equal
                    (keyword.GetProperty("total_matches").GetInt32())
                    3
                    "all tokens match across server, name and description"

                Expect.isTrue (keyword.GetProperty("truncated").GetBoolean()) "limit applied after counting"

                Expect.equal
                    (keyword.GetProperty("loaded").[0].GetProperty("server").GetString() |> nonNull)
                    "github"
                    "server returned"

                Expect.equal
                    (keyword.GetProperty("loaded").[0].GetProperty("description").GetString()
                     |> nonNull)
                    "lookup ticket"
                    "description returned"

                let named = result "named"

                Expect.equal
                    (loaded named)
                    [ "describe", false; "issue", true; "channel_01", false ]
                    "exact names first, then ordinal keyword results"

                Expect.equal (named.GetProperty("total_matches").GetInt32()) 11 "unique matches"

                Expect.equal
                    (StoreJson.readStrings (named.GetProperty("not_found").GetRawText()))
                    [ "excluded"; "absent" ]
                    "only selected tools searchable"

                let second = specs f.model.Requests[1]
                Expect.equal second["issue"] catalog.Head.spec "full schema available on the next model step"
                Expect.equal second[BuiltInTool.ToolSearch] discovery "discovery schema and description stay stable"

                let activated =
                    set [ "describe"; "issue"; "issue_labels"; "channel_01"; "channel_05" ]

                let expected =
                    catalog
                    |> List.filter (fun a -> activated.Contains a.spec.name)
                    |> List.map _.spec

                let offered = preview ()
                Expect.equal (f.store.Session s.id).Value.activatedTools activated "parallel search union is durable"
                Expect.isTrue offered.frozen "prefix stays frozen"

                Expect.allEqual
                    (f.model.Requests |> List.map _.instructions)
                    first.request.instructions
                    "original prefix across activation"

                let chars =
                    expected
                    |> List.sumBy (fun spec -> spec.name.Length + spec.description.Length + spec.schema.Length)

                Expect.equal
                    (f.host.ContextBreakdown(s.id).Value.mcpToolsTokens)
                    (int64 ((chars + 3) / 4))
                    "exact loaded schema estimate"

                f.model.Reply(fun _ -> turn "summary" [])
                Expect.isOk (f.host.Compact s.id) "compact"
                do! settle f

                Expect.isTrue
                    (f.Bodies s.id
                     |> List.exists (function
                         | MessageBody.Summary _ -> true
                         | _ -> false))
                    "compaction committed"

                Expect.equal (preview ()).request.tools offered.request.tools "compaction preserves disclosure"

                let child = childOf f s
                Expect.isEmpty child.activatedTools "children start undisclosed"

                Expect.equal
                    (f.host.PreviewRequest(child.id).Value.request.tools |> List.map _.name)
                    [ "local" ]
                    "children receive no MCP or search"

                f.CloseStore()
                use reopened = Store.Open f.directory
                use host = HostTestSupport.recoverHost (reopened, f.config)
                let preview () = host.PreviewRequest(s.id).Value

                Expect.equal
                    (preview ()).request.tools
                    offered.request.tools
                    "host restart preserves the loaded schemas"

                let retire names =
                    let removed, remaining =
                        adapters |> List.partition (fun a -> Set.contains a.spec.name names)

                    host.ReplaceToolSnapshot(removed |> List.map _.spec, fun () -> adapters <- remaining)
                    |> fst

                f.model.Reply(fun _ -> turn "ready" [])
                host.Send(s.id, [ Part.Text "resume" ]) |> Result.defaultWith failtest |> ignore
                let! idle = host.WhenIdle within
                Expect.isTrue (idle && (preview ()).frozen) "restarted host froze the discovery prefix"
                do! retire (set [ "issue"; "channel_08" ])
                let direct = preview ()
                Expect.isFalse ((specs direct.request).ContainsKey "issue") "retired schema disappears"

                Expect.isFalse
                    ((specs direct.request).ContainsKey BuiltInTool.ToolSearch)
                    "catalog reload crossed the threshold"

                Expect.isFalse direct.frozen "crossing the threshold invalidates the discovery prefix"
                Expect.isTrue (host.SyncTools(s.id, Set.remove "issue_labels")) "deselect another loaded tool"
                Expect.isFalse ((specs (preview ()).request).ContainsKey "issue_labels") "deselection removes schema"
                Expect.equal direct.request.instructions "changed" "discovery instructions removed"

                Expect.equal
                    (reopened.Session s.id).Value.activatedTools
                    activated
                    "reload and deselection preserve monotonic activations"
            }

        testCaseTask "discovery honors explicit ask and deny even in bypass mode"
        <| fun () ->
            task {
                let mutable rules =
                    { Permissions.empty with
                        ask = [ rule BuiltInTool.ToolSearch ]
                    }

                use f =
                    fixture (fun c ->
                        { c with
                            toolSnapshot = (fun () -> ToolSnapshot.defaults catalog)
                            rules = fun () -> rules
                        })

                let s =
                    createdIn
                        f
                        { settings PermissionMode.Bypass with
                            tools = selected
                        }

                f.model.Reply(fun _ -> turn "" [ search "ask" """{"names":["issue"]}""" ])
                send f s.id "approval"

                do!
                    eventually
                        (fun () ->
                            f.events
                            |> Seq.exists (function
                                | Event.PermissionRequested _ -> true
                                | _ -> false))
                        "discovery awaits approval"

                Expect.isEmpty (f.store.Session s.id).Value.activatedTools "approval precedes activation"
                let pending = f.store.Tasks s.id |> List.exactlyOne
                f.model.Reply(fun _ -> turn "done" [])
                Expect.isOk (f.host.Answer(pending.id, true)) "approve"
                do! settle f

                rules <-
                    { Permissions.empty with
                        deny = [ rule BuiltInTool.ToolSearch ]
                    }

                f.model.Reply(fun _ -> turn "" [ search "deny" """{"names":["describe"]}""" ])
                f.model.Reply(fun _ -> turn "done" [])
                send f s.id "policy changed"
                do! settle f
                Expect.equal (outcomeOf f s "deny") (Outcome.Denied "A deny rule blocks tool_search.") "explicit deny"

                Expect.equal
                    (f.store.Session s.id).Value.activatedTools
                    (Set.singleton "issue")
                    "only approved search activated tools"
            }
    ]
