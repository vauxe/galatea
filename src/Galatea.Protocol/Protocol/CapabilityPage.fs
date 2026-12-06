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

[<RequireQualifiedAccess>]
type CapabilityPage =
    | Session of sessionId: string * entries: CapabilityEntry list * cursor: string option
    | Draft of entries: CapabilityEntry list * cursor: string option * inheritedTools: string list option

    member this.session_id =
        match this with
        | CapabilityPage.Session(id, _, _) -> Some id
        | CapabilityPage.Draft _ -> None

    member this.entries =
        match this with
        | CapabilityPage.Session(_, entries, _)
        | CapabilityPage.Draft(entries, _, _) -> entries

    member this.cursor =
        match this with
        | CapabilityPage.Session(_, _, cursor)
        | CapabilityPage.Draft(_, cursor, _) -> cursor

    member this.inherited_tools =
        match this with
        | CapabilityPage.Session _ -> None
        | CapabilityPage.Draft(_, _, inherited) -> inherited
