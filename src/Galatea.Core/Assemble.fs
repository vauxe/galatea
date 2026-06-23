namespace Galatea.Core

// Pure: furnish a finite attention view from the two standing givens (the seeded constitution + the grown standing
// self) + the recent tail + the catalog, trimmed to the real window. Reads no State; the shell supplies the inputs.
module Assemble =

    let private whoOf (Sender s) = s

    let private partsOf (m: Moment) : Part list =
        match m with
        | Heard msg -> Text (whoOf msg.source + ": ") :: msg.content
        | Said s -> [ Text ("I: " + s) ]
        | Noted (ToolRef t, outcome) ->                 // quarantined, attributed, untrusted; images flow through
            match outcome with
            | Returned ps -> Text ("[tool " + t + "] ") :: ps
            | Refused r -> [ Text ("[tool " + t + "] refused — " + r) ]
        | Compressed parts -> Text "[earlier — condensed; recall to retrieve verbatim] " :: parts // the autonomic working-context condensation

    // Render moments to parts and measure their char cost — pure, exposed so the shell's compress reflex can size the
    // recent tail against the same budget assemble trims to (no second, drifting measure).
    let renderMoments (moments: Moment list) : Part list = moments |> List.collect partsOf
    let partsLength (parts: Part list) : int = parts |> List.sumBy (function Text t -> t.Length | Image _ -> 0)

    let private momentLen (m: Moment) = partsLength (renderMoments [ m ])

    // Trim the recent tail to a char budget at MOMENT granularity: keep the newest moments (the list is oldest-first)
    // whose cumulative render fits, always keeping at least the newest (the live working thread). Older moments are
    // dropped WHOLE — the autonomic compress reflex (Runtime) is what condenses an overflow losslessly; this is only the
    // final backstop bound. A single newest moment larger than the budget is kept whole (oversized tool output is
    // blob-folded and compress clamps upstream, so this is rare). Whole moments, not split parts: each becomes one native
    // turn, so the boundary stays clean.
    let private trimMoments (budget: int) (recent: Moment list) : Moment list =
        let rec take acc used =
            function
            | m :: older ->
                let l = momentLen m
                if List.isEmpty acc || used + l <= budget then take (m :: acc) (used + l) older else acc
            | [] -> acc
        take [] 0 (List.rev recent) // iterate newest→oldest; prepending yields oldest-first

    // Frame one standing given as a labeled block (the label first-person because this is the seed the model wakes into,
    // ARCHITECTURE § The standing frame — content, not engineering prose). An empty given contributes nothing — never a
    // blank header.
    let private frame (label: string) (parts: Part list) : Part list =
        match parts with
        | [] -> []
        | ps -> (Text(label + "\n") :: ps) @ [ Text "\n\n" ]

    // The standing frame is two distinct givens, both furnished unconditionally and NEVER trimmed: the constitution
    // (the seeded given, the spine) and the standing self (grown, self-authored, revisable by the mind). They are framed
    // into `system`. Recent (volatile) is trimmed to whatever char budget the two leave. The catalog rides through to
    // the adapter, which renders it as native tool definitions (not text in the frame).
    let assemble (budget: Budget) (constitution: Part list) (standingSelf: Part list) (recent: Moment list) (catalog: ToolCatalog) : Prompt =
        let left = max 0 (budget.chars - partsLength constitution - partsLength standingSelf) // the givens kept whole; recent trimmed
        { system =
            frame "My constitution — the given I woke into, not rules imposed on me:" constitution
            @ frame "Who I am now — my own, and mine to revise:" standingSelf
          recent = trimMoments left recent
          catalog = catalog }
