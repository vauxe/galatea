namespace Galatea.Core

// Pure: furnish a finite attention view from the two standing givens (the seeded constitution + the grown standing
// self) + the recent tail of projected Turns + the catalog, trimmed to the real window. Reads no State; the shell
// supplies the inputs (the shell projects the Event ledger into the recent Turn list; assemble only frames and trims).
module Assemble =

    let rec private blockLen (b: Block) : int =
        match b with
        | Text t -> t.Length
        | Image _ -> 0
        | Call (_, ToolRef t, Args a) -> t.Length + a.Length
        | Result (_, ToolRef t, outcome) ->
            t.Length + (match outcome with Returned bs -> List.sumBy blockLen bs | Refused r -> r.Length)

    // Exposed so the shell's compress reflex sizes the recent tail against the same measure assemble trims to.
    let blocksLength (bs: Block list) : int = List.sumBy blockLen bs
    let turnLength (t: Turn) : int = blocksLength t.content + (match t.reasoning with Some r -> r.Length | None -> 0)
    let turnsLength (ts: Turn list) : int = List.sumBy turnLength ts

    // Trim the recent tail to a char budget at TURN granularity: keep the newest turns (the list is oldest-first) whose
    // cumulative cost fits, always keeping at least the newest (the live working thread). Older turns are dropped WHOLE —
    // the autonomic compress reflex (Runtime) condenses an overflow losslessly; this is only the final backstop bound.
    let private trimTurns (budget: int) (recent: Turn list) : Turn list =
        let rec take acc used =
            function
            | t :: older ->
                let l = turnLength t
                if List.isEmpty acc || used + l <= budget then take (t :: acc) (used + l) older else acc
            | [] -> acc
        take [] 0 (List.rev recent)

    // Frame one standing given as a labeled block (the label first-person because this is the seed the model wakes into,
    // ARCHITECTURE § The standing frame — content, not engineering prose). An empty given contributes nothing.
    let private frame (label: string) (parts: Block list) : Block list =
        match parts with
        | [] -> []
        | ps -> (Text(label + "\n") :: ps) @ [ Text "\n\n" ]

    // The standing frame is two distinct givens, both furnished unconditionally and NEVER trimmed: the constitution (the
    // seeded given, the spine) and the standing self (grown, self-authored, revisable by the mind), each framed with its
    // label. Exposed so the shell's compress reflex sizes its headroom against the SAME framed length assemble trims to
    // (the labels + separators cost real chars — sizing compress against the raw givens would let assemble hard-trim a
    // turn compress believed it preserved).
    let frameSystem (constitution: Block list) (standingSelf: Block list) : Block list =
        frame "My constitution — the given I woke into, not rules imposed on me:" constitution
        @ frame "Who I am now — my own, and mine to revise:" standingSelf

    // The char budget left for the recent tail once the framed standing frame is accounted for — the exact bound assemble
    // trims to, so compress and assemble agree to the char.
    let recentBudget (budget: Budget) (constitution: Block list) (standingSelf: Block list) : int =
        max 0 (budget.chars - blocksLength (frameSystem constitution standingSelf))

    // Recent (volatile) is trimmed to whatever char budget the framed givens leave. The catalog rides through to the
    // adapter, which renders it as native tool definitions (not text in the frame).
    let assemble (budget: Budget) (constitution: Block list) (standingSelf: Block list) (recent: Turn list) (catalog: ToolCatalog) : Prompt =
        let system = frameSystem constitution standingSelf
        { system = system
          recent = trimTurns (recentBudget budget constitution standingSelf) recent
          catalog = catalog }
