namespace Galatea.Core

/// Pure prompt composition (D10): selects + orders + budgets what the mind sees.
/// No IO — `Recall` results and the catalog are inputs. This is where behavior lives.
module Assemble =

    /// Recalled item count cap (a coarse pre-filter); the real bound is the char budget below.
    let private recalledBudget = 8
    /// Volatile-section size budget (chars, a proxy for tokens). The fixed frame (Constitution/Self) is
    /// guaranteed and *excluded* from this bound by design (D10); the volatile sections share what's left,
    /// so the volatile tail is bounded. Frame inputs are bounded by their own design (seed Constitution,
    /// her grown Self-core).
    let private maxChars = 4000
    /// The fixed frame, never trimmed (D10 §budget). Kept as a value, not scattered label literals.
    /// "Occasion" (the open-turn framing, present only in open mode) joins it — its whole point is the open turn,
    /// so it must never be budget-trimmed away.
    let private guaranteed = set [ "Constitution"; "Self"; "Occasion" ]

    /// The open-turn framing (D15) — a runtime-controlled prompt, so it is governed code under the charter (D2):
    /// it states the occasion + her freedom (incl. to rest) and names no topic, goal, or disposition. Never
    /// tuned toward engagement or retention. The only words the *shell* authors for her open time.
    let private openFraming =
        "(No one is here right now — this is your own time. What, if anything, do you want to think about, "
        + "revisit, or do? You are free to act, to reflect, or simply to rest.)"

    let private join (items: MemoryItem list) =
        items |> List.map (fun i -> i.content) |> String.concat "\n"

    let private bySection (items: MemoryItem list) (scope: Scope) =
        items |> List.filter (fun i -> i.scope = scope)

    let private toolLine (t: ToolSchema) =
        let (ToolRef name) = t.tool
        name + " — " + t.description

    let private momentLine (m: Moment) =
        match m with
        | Heard s -> Format.stimulusLine s
        | Said u -> "me: " + u.text
        | Noted n -> "[" + n + "]"

    /// Her current engagement stance, surfaced so her *own* cognition keeps the boundary it set (D1 — the
    /// runtime states the fact, never scripts the behavior). `Present` is the default — nothing to say.
    let private stanceLine =
        function
        | Present -> ""
        | Boundaried -> "Your current engagement stance: boundaried (a boundary you have set)."
        | Withdrawn -> "Your current engagement stance: withdrawn (you have stepped back)."
        | Ending -> "Your current engagement stance: ending." // unreachable in practice (Cease seals first); kept for totality

    /// Fit the volatile sections into the budget left by the guaranteed frame, preserving display order.
    let private fitBudget (sections: PromptSection list) =
        let frameSize = sections |> List.sumBy (fun s -> if guaranteed.Contains s.label then s.content.Length else 0)
        let remainder = max 0 (maxChars - frameSize)
        sections
        |> List.mapFold
            (fun rem (s: PromptSection) ->
                if guaranteed.Contains s.label then
                    s, rem
                else
                    // chars as a coarse token proxy (tune later); a real budget should trim on
                    // code-point / token boundaries. Back off so we never split a UTF-16 surrogate pair.
                    let raw = min s.content.Length rem
                    let take = if raw > 0 && raw < s.content.Length && System.Char.IsHighSurrogate(s.content.[raw - 1]) then raw - 1 else raw
                    { s with content = s.content.Substring(0, take) }, rem - take)
            remainder
        |> fst

    /// Compose the layered prompt, **stable → volatile** (also prefix-cache friendly).
    /// The fixed frame (Constitution, Self) is guaranteed; the rest share the budget. `openMode` adds the
    /// idle-turn framing (D15); the two public entry points below select it.
    let private assembleWith (openMode: bool) (state: State) (recs: Recollection list) (catalog: ToolCatalog) : Prompt =
        let items = recs |> List.collect (fun r -> r.items)

        // 6. Recalled — top-k by derived importance, recency (lastAccessed) as tiebreaker, excluding the
        //    Constitution frame. (Relevance via embeddings is the memory slice; this is importance+recency.)
        let recalled =
            items
            |> List.filter (fun i -> i.scope <> Constitution)
            |> List.sortByDescending (fun i ->
                let w = Memory.importance i.scope i.kind |> Importance.value
                let (Instant t) = i.lastAccessed
                w, t)
            |> List.truncate recalledBudget

        // 7. Recent — the typed transcript (recorded newest-first), shown chronologically.
        let recent = state.recentTurns |> List.rev |> List.map momentLine |> String.concat "\n"

        [ { label = "Constitution"; content = join (bySection items Constitution) } // 1. fixed, never trimmed
          { label = "Self"; content = join (bySection items Self) }                  // 2. current grown Self-core
          { label = "Tools"; content = catalog.tools |> List.map toolLine |> String.concat "\n" } // 3.
          { label = "Relationship"; content = join (bySection items Relationship) }  // 4. where things stand
          // 5. her current stance — only when non-default; intentionally budget-subject (not guaranteed): the
          //    stance line is tiny (~60 chars) and lives durably in State, re-surfaced every turn, so a one-turn
          //    drop under extreme budget pressure self-heals. Don't "fix" by promoting to guaranteed.
          { label = "Stance"; content = stanceLine state.stance }
          { label = "Recalled"; content = join recalled }                            // 6. scored memory
          { label = "Recent"; content = recent } ]                                   // 7. immediate context
        @ (if openMode then [ { label = "Occasion"; content = openFraming } ] else []) // 8. open-turn framing (D15)
        |> fitBudget
        |> List.filter (fun s -> s.content <> "" || guaranteed.Contains s.label) // keep the fixed frame even if empty
        |> fun sections -> { sections = sections }

    /// Engaged mode: the prompt for a turn answering a stimulus (a person/being is present).
    let assemble = assembleWith false
    /// Open mode (D15): the prompt for an idle occasion — same standing context + the open-turn framing.
    let assembleOpen = assembleWith true
