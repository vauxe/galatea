namespace Galatea.Protocol

open System
open Galatea.App.Common.ResultWorkflow

type CapabilityEntry =
    {
        name: string
        description: string
        description_truncated: bool option
        source: string
        selected: bool
    }

module internal CapabilityEntry =
    let sourceLabel tool source =
        if tool = "skill" && source = "Galatea" then
            "Skill"
        elif source = "Galatea" then
            "Built-in"
        elif source.StartsWith("MCP (", StringComparison.Ordinal) && source.EndsWith ')' then
            "MCP · " + source[5 .. source.Length - 2]
        else
            source

    let matches (query: string) (name: string) (description: string) (source: string) =
        let contains (text: string) =
            text.Contains(query, StringComparison.OrdinalIgnoreCase)

        contains name
        || contains description
        || contains source
        || contains (sourceLabel name source)

type CapabilityPage =
    {
        session_id: string option
        entries: CapabilityEntry list
        cursor: string option
        inherited_tools: string list option
    }

module internal CapabilityPage =
    let validate page =
        result {
            let! _ = traverseOption (RequestChecks.identity "$.items.session_id") page.session_id

            do!
                check
                    (page.session_id.IsNone || page.inherited_tools.IsNone)
                    "$.items.inherited_tools is only available for drafts."

            do! RequestChecks.toolNames "$.items.inherited_tools" page.inherited_tools
            return page
        }
