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

    // Exposed so the shell measures against the same lengths assemble trims to (budget accounting via inputChars, and the near-overflow sizing — § The window).
    let blocksLength (bs: Block list) : int = List.sumBy blockLen bs
    let turnLength (t: Turn) : int = blocksLength t.content + (match t.reasoning with Some r -> r.Length | None -> 0)
    let turnsLength (ts: Turn list) : int = List.sumBy turnLength ts

    // Trim the recent tail to a char budget at TURN granularity: keep the newest turns (the list is oldest-first) whose
    // cumulative cost fits, always keeping at least the newest (the live working thread). Older turns are dropped WHOLE
    // by recency — lossless (they stay in the ledger, reached by recall / search; § The window), and the model can write
    // a checkpoint turn before the drop. This trim is the mechanical bound. Public so the loop bounds its in-memory tail
    // (and rehydrate restores it) to the SAME budget the prompt is trimmed to — one bound, not an arbitrary turn count.
    let trimTurns (budget: int) (recent: Turn list) : Turn list =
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
    // seeded given, the spine) and the profile (grown, self-authored, revisable by the mind), each framed with its
    // label. Exposed so the shell's near-overflow sizing (§ The window) measures against the SAME framed length assemble
    // trims to (the labels + separators cost real chars, so sizing against the raw givens would mis-measure the bound).
    let frameSystem (constitution: Block list) (profile: Block list) : Block list =
        frame "My constitution — the given I woke into:" constitution
        @ frame "Who I am now — the profile I author and revise:" profile

    // The total measurable char size of one assembled input (the WHOLE prompt: framed givens + recent tail + the tool
    // catalog's names/descriptions/schemas). Paired with the provider's RETURNED input-token count it gives the actual
    // chars↔tokens ratio for THIS content. Images count 0 (their bytes ride the wire but the body has no char measure for
    // them — the residual blind spot the ratio absorbs directionally + the overflow recovery backstops).
    let private catalogLength (c: ToolCatalog) : int =
        c.tools |> List.sumBy (fun s -> let (ToolRef n) = s.tool in n.Length + s.description.Length + (match s.schema with Some j -> j.Length | None -> 0))
    let inputChars (p: Prompt) : int = blocksLength p.system + turnsLength p.recent + catalogLength p.catalog

    // Estimate the char budget toward a TOKEN target using the provider's RETURNED usage — closing the loop on the real
    // context limit WITHOUT a local tokenizer (the body never tokenizes; it reads the count the provider returns). DIRECT
    // estimate: `inputChars / observed` is the actual chars-per-token of the whole last input, so `target * ratio` is the
    // char budget that would fit `target` input tokens (the ratio over the WHOLE input — frame + tail + catalog — captures
    // the fixed overhead, unlike a tail-only scaling). The per-think CHANGE is damped to ±50%: the ratio is noisy (images
    // count 0 chars), so don't slam the budget to a single estimate — converge over a think or two; the context-overflow
    // recovery backstops any overshoot. `observed`/`inputChars` <= 0 (no usage yet, e.g. the first think) leaves it
    // unchanged — the static config bootstraps it. Result floored/capped to sane bounds.
    let adaptChars (current: int) (target: int) (inputChars: int) (observed: int) : int =
        if observed <= 0 || inputChars <= 0 || target <= 0 then current
        else
            let desired = int (float target * float inputChars / float observed)
            let damped = max (current / 2) (min (current + current / 2) desired) // at most ±50% per think
            max 2000 (min 2_000_000 damped)

    // The char budget left for the recent tail once the framed standing frame is accounted for — the exact bound assemble
    // trims to (and the shell's near-overflow sizing measures against, § The window).
    let recentBudget (budget: Budget) (constitution: Block list) (profile: Block list) : int =
        max 0 (budget.chars - blocksLength (frameSystem constitution profile))

    // Recent (volatile) is trimmed to whatever char budget the framed givens leave. The catalog rides through to the
    // adapter, which renders it as native tool definitions (not text in the frame).
    let assemble (budget: Budget) (constitution: Block list) (profile: Block list) (recent: Turn list) (catalog: ToolCatalog) : Prompt =
        let system = frameSystem constitution profile
        { system = system
          recent = trimTurns (recentBudget budget constitution profile) recent
          catalog = catalog }
