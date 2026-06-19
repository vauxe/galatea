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
    /// Native-media window (D13): the most recent moments render images as native `Image` parts (the model sees
    /// them); older Heard moments degrade their images to a `[image]` text marker. Bounds how many images a turn
    /// re-sends — the cost knob (the current message is always inside it). Empirical; tuned with running code.
    let private mediaWindow = 6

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

    /// A moment as prompt parts. `native` keeps a Heard stimulus's images as `Image` parts (the model sees
    /// them); else they degrade to a `[image]` text marker (the moment is older than the media window).
    let private momentParts (native: bool) (m: Moment) : Part list =
        match m with
        | Heard s ->
            let body =
                s.content
                |> List.map (function
                    | Image b -> if native then Image b else Text "[image]"
                    | Text t -> Text t)
            Text(Format.whoOf s.source + ": ") :: body
        | Said u -> [ Text("me: " + u.text) ]
        | Noted n -> [ Text("[" + n + "]") ]

    /// A text-only section (empty → no parts). Most sections are this; only Recent carries media.
    let private textSection label (s: string) =
        { label = label; parts = (if s = "" then [] else [ Text s ]) }

    /// A section's text length — the char-budget proxy. Media parts are refs: they cost nothing here (their
    /// real cost is bounded by `mediaWindow`, not the char budget), and are never trimmed or split.
    let private textLen (s: PromptSection) = s.parts |> List.sumBy (function Text t -> t.Length | Image _ -> 0)

    let private sectionEmpty (s: PromptSection) =
        s.parts |> List.forall (function Text t -> t = "" | Image _ -> false)

    /// Trim a section's TEXT parts to a char budget (surrogate-safe), passing media through untouched.
    /// Returns the trimmed parts and the budget left.
    let private trimParts (budget: int) (parts: Part list) : Part list * int =
        parts
        |> List.mapFold
            (fun rem p ->
                match p with
                | Image _ -> p, rem
                | Text t ->
                    let raw = min t.Length rem
                    let take = if raw > 0 && raw < t.Length && System.Char.IsHighSurrogate(t.[raw - 1]) then raw - 1 else raw
                    Text(t.Substring(0, take)), rem - take)
            budget

    /// Fit the volatile sections into the budget left by the guaranteed frame, preserving display order.
    let private fitBudget (sections: PromptSection list) =
        let frameSize = sections |> List.sumBy (fun s -> if guaranteed.Contains s.label then textLen s else 0)
        let remainder = max 0 (maxChars - frameSize)
        sections
        |> List.mapFold
            (fun rem (s: PromptSection) ->
                if guaranteed.Contains s.label then s, rem
                else
                    let parts', rem' = trimParts rem s.parts
                    { s with parts = parts' }, rem')
            remainder
        |> fst

    /// Compose the layered prompt, **stable → volatile** (also prefix-cache friendly).
    /// The fixed frame (Constitution, Self) is guaranteed; the rest share the budget. `openMode` adds the
    /// idle-turn framing (D15); the two public entry points below select it.
    let private assembleWith (openMode: bool) (state: State) (recs: Recollection list) (catalog: ToolCatalog) : Prompt =
        let items = recs |> List.collect (fun r -> r.items)

        // Recalled — the scored subset, already ranked by the Memory adapter (D9: relevance + recency +
        // importance, via `Memory.recallScore`). `assemble` trusts that order; it only drops the Constitution
        // frame (shown above) and caps the count. Ranking is recall's job, not the prompt-builder's.
        let recalled =
            items
            |> List.filter (fun i -> i.scope <> Constitution)
            |> List.truncate recalledBudget

        // Recent — the typed transcript (recorded newest-first), shown chronologically (D13: images within the
        // media window render natively, older ones degrade to a text marker — see `momentParts`).
        let moments = state.recentTurns |> List.rev
        let n = List.length moments
        let recentParts =
            moments
            |> List.mapi (fun i m -> (if i > 0 then [ Text "\n" ] else []) @ momentParts (i >= n - mediaWindow) m)
            |> List.concat

        [ textSection "Constitution" (join (bySection items Constitution)) // 1. fixed, never trimmed
          textSection "Self" (join (bySection items Self))                 // 2. current grown Self-core
          textSection "Tools" (catalog.tools |> List.map toolLine |> String.concat "\n") // 3.
          textSection "Relationship" (join (bySection items Relationship)) // 4. where things stand
          textSection "Recalled" (join recalled)                           // 5. scored memory
          { label = "Recent"; parts = recentParts } ]                      // 6. immediate context (may carry media)
        @ (if openMode then [ textSection "Occasion" openFraming ] else []) // 7. open-turn framing (D15)
        |> fitBudget
        |> List.filter (fun s -> not (sectionEmpty s) || guaranteed.Contains s.label) // keep the fixed frame even if empty
        |> fun sections -> { sections = sections }

    /// Engaged mode: the prompt for a turn answering a stimulus (a person/being is present).
    let assemble = assembleWith false
    /// Open mode (D15): the prompt for an idle occasion — same standing context + the open-turn framing.
    let assembleOpen = assembleWith true
