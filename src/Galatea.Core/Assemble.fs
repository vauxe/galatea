namespace Galatea.Core

// Pure: furnish a finite attention view from the standing givens (the seeded constitution + model-authored pinned
// memory entries) + mandatory view metadata + the recent tail of projected messages + the catalog, trimmed to the
// real window. Reads no State; the shell supplies the inputs (the shell projects the Event ledger into the recent
// Message list; assemble only frames and trims).
module Assemble =

    let rec private partLen (part: Part) : int =
        match part with
        | Text t -> t.Length
        | Image _ -> 0
        | ToolCall(_, ToolName t, Args a) -> t.Length + a.Length
        | ToolResult(_, ToolName t, outcome) ->
            t.Length
            + (match outcome with
               | Returned parts -> List.sumBy partLen parts
               | Refused r -> r.Length)

    // Exposed so the shell measures against the same lengths assemble trims to (budget accounting via inputChars, and the near-overflow sizing — § Derived Rules, bounded window).
    let partsLength (parts: Part list) : int = List.sumBy partLen parts

    let messageLength (m: Message) : int =
        partsLength m.content
        + (match m.reasoning with
           | Some r -> r.Length
           | None -> 0)

    let messagesLength (messages: Message list) : int = List.sumBy messageLength messages

    // Trim the recent tail to a char budget at message granularity: keep the newest messages (the list is oldest-first) whose
    // cumulative cost fits, always keeping at least the newest (the live working context). Older messages are dropped WHOLE
    // by recency — lossless (they stay in the ledger, reached by recall / search; § Derived Rules, bounded window), and the model can write
    // a checkpoint message before the drop. This trim is the mechanical bound. Public so the loop bounds its in-memory tail
    // (and rehydrate restores it) to the SAME budget the prompt is trimmed to — one bound, not an arbitrary message count.
    let trimMessages (budget: int) (recent: Message list) : Message list =
        let rec take acc used =
            function
            | m :: older ->
                let l = messageLength m

                if List.isEmpty acc || used + l <= budget then
                    take (m :: acc) (used + l) older
                else
                    acc
            | [] -> acc

        take [] 0 (List.rev recent)

    // Frame one standing given as a labeled block. An empty given contributes nothing.
    let private frame (label: string) (parts: Part list) : Part list =
        match parts with
        | [] -> []
        | ps -> (Text(label + "\n") :: ps) @ [ Text "\n\n" ]

    // The standing frame is two distinct givens, both furnished unconditionally and NEVER trimmed: the constitution (the
    // seeded required given) and the pinned memory entries (model-authored; the model decides which entries ride every
    // frame), each framed with its label. Exposed so the shell's near-overflow sizing (§ Derived Rules, bounded window)
    // measures against the SAME framed length assemble trims to (the labels + separators cost real chars, so sizing
    // against the raw givens would mis-measure the bound).
    let frameSystem (constitution: Part list) (pinned: Part list) : Part list =
        frame "Constitution — seeded required context:" constitution
        @ frame "Pinned — model-authored, furnished every model call:" pinned

    // The total measurable char size of one assembled input (the WHOLE prompt: framed givens + recent tail + the tool
    // catalog's names/descriptions/schemas). Paired with the provider's RETURNED input-token count it gives the actual
    // chars↔tokens ratio for THIS content. Images count 0 (their bytes ride the wire but the runtime has no char measure for
    // them — the residual blind spot the ratio absorbs directionally + the overflow recovery backstops).
    let private catalogLength (c: ToolCatalog) : int =
        c.tools
        |> List.sumBy (fun s ->
            let (ToolName n) = s.tool in

            n.Length
            + s.description.Length
            + (match s.schema with
               | Some j -> j.Length
               | None -> 0))

    let inputChars (p: Prompt) : int =
        partsLength p.system + messagesLength p.recent + catalogLength p.catalog

    // Estimate the char budget toward a TOKEN target using the provider's RETURNED usage — closing the loop on the real
    // context limit WITHOUT a local tokenizer (the runtime never tokenizes; it reads the count the provider returns). DIRECT
    // estimate: `inputChars / observed` is the actual chars-per-token of the whole last input, so `target * ratio` is the
    // char budget that would fit `target` input tokens (the ratio over the WHOLE input — frame + tail + catalog — captures
    // the fixed overhead, unlike a tail-only scaling). The per-model-call CHANGE is damped to ±50%: the ratio is noisy (images
    // count 0 chars), so don't slam the budget to a single estimate — converge over a model call or two; the context-overflow
    // recovery backstops any overshoot. `observed`/`inputChars` <= 0 (no usage yet, e.g. the first model call) leaves it
    // unchanged — the static config bootstraps it. Result floored/capped to sane bounds.
    let adaptChars (current: int) (target: int) (inputChars: int) (observed: int) : int =
        if observed <= 0 || inputChars <= 0 || target <= 0 then
            current
        else
            let desired = int (float target * float inputChars / float observed)
            let damped = max (current / 2) (min (current + current / 2) desired) // at most ±50% per model call
            max 2000 (min 2_000_000 damped)

    // The char budget left for the recent tail once the framed standing frame is accounted for — the exact bound assemble
    // trims to (and the shell's near-overflow sizing measures against, § Derived Rules, bounded window).
    let recentBudget (budget: Budget) (constitution: Part list) (pinned: Part list) : int =
        max 0 (budget.chars - partsLength (frameSystem constitution pinned))

    // Recent (volatile) is trimmed to whatever char budget the framed givens leave. Mandatory view metadata is a
    // prefix: it is not ledger history and must not be the first thing trimmed when ordinary recent history fills the
    // tail. The catalog rides through to the adapter, which renders it as native tool definitions (not text in the frame).
    let assembleWithRecentPrefix
        (budget: Budget)
        (constitution: Part list)
        (pinned: Part list)
        (prefix: Message list)
        (recent: Message list)
        (catalog: ToolCatalog)
        : Prompt =
        let system = frameSystem constitution pinned

        let ordinaryBudget =
            max 0 (recentBudget budget constitution pinned - messagesLength prefix)

        { system = system
          recent = prefix @ trimMessages ordinaryBudget recent
          catalog = catalog }

    let assemble
        (budget: Budget)
        (constitution: Part list)
        (pinned: Part list)
        (recent: Message list)
        (catalog: ToolCatalog)
        : Prompt =
        assembleWithRecentPrefix budget constitution pinned [] recent catalog
