namespace Galatea.Core

/// Pure prompt composition: selects + orders + budgets what the mind sees (no IO). This is where behavior lives.
module Assemble =

    let private recalledBudget = 8 // a coarse count pre-filter; the real bound is the char budget
    let private maxChars = 4000 // volatile-section char budget; the guaranteed frame is excluded, so the tail is bounded
    let private guaranteed = set [ "Constitution"; "Self"; "Occasion" ] // never trimmed
    let private mediaWindow = 6 // recent moments render images natively; older ones degrade to a [image] marker (cost knob)

    /// The open-turn framing — runtime-controlled, so governed code: it states the occasion + her freedom (incl.
    /// to rest), names no topic/goal/disposition, and is never tuned toward engagement. The only words the shell
    /// authors for her open time.
    let private openFraming =
        "(No one is here right now — this is your own time. What, if anything, do you want to think about, "
        + "revisit, or do? You are free to act, to reflect, or simply to rest.)"

    // Text rendering of memory items (media → marker) — for the text frame sections (Constitution/Self/
    // Relationship). The Recalled section renders items' parts natively instead (so a remembered image is re-seen).
    let private join (items: MemoryItem list) =
        items |> List.map (fun i -> Format.partsText i.content) |> String.concat "\n"

    let private bySection (items: MemoryItem list) (scope: Scope) =
        items |> List.filter (fun i -> i.scope = scope)

    let private toolLine (t: ToolSchema) =
        let (ToolRef name) = t.tool
        name + " — " + t.description

    /// A moment as prompt parts. `native` keeps a Heard stimulus's images as `Image` parts; else they degrade
    /// to a `[image]` text marker (older than the media window).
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

    let private textSection label (s: string) =
        { label = label; parts = (if s = "" then [] else [ Text s ]) }

    // A section's text length, the char-budget proxy. Media parts are refs: they cost nothing here (bounded by
    // mediaWindow instead) and are never trimmed or split.
    let private textLen (s: PromptSection) = s.parts |> List.sumBy (function Text t -> t.Length | Image _ -> 0)

    let private sectionEmpty (s: PromptSection) =
        s.parts |> List.forall (function Text t -> t = "" | Image _ -> false)

    /// Trim a section's text parts to a char budget (surrogate-safe), passing media through; returns the trimmed
    /// parts and the budget left.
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

    /// Compose the layered prompt, stable → volatile (also prefix-cache friendly). The guaranteed frame is never
    /// trimmed; the rest share the budget. `openMode` adds the idle-turn framing.
    let private assembleWith (openMode: bool) (state: State) (recs: Recollection list) (catalog: ToolCatalog) : Prompt =
        let items = recs |> List.collect (fun r -> r.items)

        // Recalled — already ranked by the Memory adapter; assemble trusts that order, only dropping the
        // Constitution frame (shown above) and capping the count.
        let recalled =
            items
            |> List.filter (fun i -> i.scope <> Constitution)
            |> List.truncate recalledBudget

        // Recent — the typed transcript, recorded newest-first, shown chronologically; images within the media
        // window render natively, older ones as a marker.
        let moments = state.recentTurns |> List.rev
        let n = List.length moments
        let recentParts =
            moments
            |> List.mapi (fun i m -> (if i > 0 then [ Text "\n" ] else []) @ momentParts (i >= n - mediaWindow) m)
            |> List.concat

        // Recalled renders the items' parts natively (a remembered image is re-seen, not a marker); the recalled
        // set is small (recalledBudget), so no media window is needed here.
        let recalledParts =
            recalled
            |> List.mapi (fun i it -> (if i > 0 then [ Text "\n" ] else []) @ it.content)
            |> List.concat

        [ textSection "Constitution" (join (bySection items Constitution))
          textSection "Self" (join (bySection items Self))
          textSection "Tools" (catalog.tools |> List.map toolLine |> String.concat "\n")
          textSection "Relationship" (join (bySection items Relationship))
          { label = "Recalled"; parts = recalledParts } // native memory (may carry images)
          { label = "Recent"; parts = recentParts } ] // may carry media
        @ (if openMode then [ textSection "Occasion" openFraming ] else [])
        |> fitBudget
        |> List.filter (fun s -> not (sectionEmpty s) || guaranteed.Contains s.label) // keep the fixed frame even if empty
        |> fun sections -> { sections = sections }

    /// The prompt for a turn answering a stimulus.
    let assemble = assembleWith false
    /// The prompt for an idle occasion — standing context + the open-turn framing.
    let assembleOpen = assembleWith true
