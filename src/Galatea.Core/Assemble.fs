namespace Galatea.Core

/// Pure prompt composition (D10): selects + orders + budgets what the mind sees.
/// No IO — `Recall` results and the catalog are inputs. This is where behavior lives.
module Assemble =

    /// Recalled budget: the most surfaced general (non-spine) memories.
    let private recalledBudget = 8

    let private join (items: MemoryItem list) =
        items |> List.map (fun i -> i.content) |> String.concat "\n"

    let private bySection (items: MemoryItem list) (scope: Scope) =
        items |> List.filter (fun i -> i.scope = scope)

    let private toolLine (t: ToolSchema) =
        let (ToolRef name) = t.tool
        name + " — " + t.description

    let private stimulusLine (s: Stimulus) =
        match s.content with
        | Text t ->
            match s.source with
            | Person (PersonId p) -> p + ": " + t
            | Being (BeingId b) -> b + ": " + t
            | System -> "system: " + t

    /// Compose the layered prompt, **stable → volatile** (also prefix-cache friendly).
    /// The fixed frame (Constitution, Self, Directives) is guaranteed; Recalled/Recent share what's left.
    let assemble (state: State) (recs: Recollection list) (catalog: ToolCatalog) : Prompt =
        let items = recs |> List.collect (fun r -> r.items)

        // 6. Recalled memories — the denser, less-reconstructable Insights, top-k by derived importance.
        //    (Budget/dedup against the scope frame is a tuning knob, left to running code.)
        let recalled =
            items
            |> List.filter (fun i -> i.kind = Insight)
            |> List.sortByDescending (fun i -> Memory.importance i.scope i.kind |> Importance.value)
            |> List.truncate recalledBudget

        let recent =
            let turns = state.recentTurns |> List.rev
            let now = state.currentStimulus |> Option.map stimulusLine |> Option.toList
            (turns @ now) |> String.concat "\n"

        let sections =
            [ { label = "Constitution"; content = join (bySection items Constitution) } // 1. fixed, never trimmed
              { label = "Self"; content = join (bySection items Self) }                  // 2. current grown Self-core
              { label = "Tools"; content = catalog.tools |> List.map toolLine |> String.concat "\n" } // 3.
              { label = "Relationship"; content = join (bySection items Relationship) }  // 4. where things stand
              { label = "Directives"; content = state.directives |> String.concat "\n" } // 5. honesty findings, always-on
              { label = "Recalled"; content = join recalled }                            // 6. scored, prefer Insights
              { label = "Recent"; content = recent } ]                                   // 7. immediate context, last
            |> List.filter (fun s -> s.content <> "" || s.label = "Constitution") // keep Constitution even if empty

        { sections = sections }
