namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

// The body's autonomic working-context reflex (ARCHITECTURE § The derivation). When the recent tail outgrows the
// attention window, it condenses the OLDER overflow into one summary `Turn` and keeps the newest tail VERBATIM (the
// live working thread). Three bounds the design forces: lossless underneath (never journaled, rebuilt verbatim on
// restart; `recall` reaches the source past any condensation), never overrides (emits no effect, sets nothing), neutral
// (the condenser only condenses, never toward a disposition). A conditional reflex (fires only when the window fills),
// never invoked by the mind; the condenser is the rented Mind, and on no answer a mechanical marker (still lossless).
module Compress =

    [<Literal>]
    let private marker = "[earlier — condensed; recall to retrieve verbatim] "
    [<Literal>]
    let private fallbackMarker = "(earlier context condensed — recall to retrieve it verbatim)"

    // The condensed span as one summary Turn: a User turn the adapter renders as a plain context message (it carries no
    // tool blocks, so it never dangles a pairing). The marker prefixes the condensation so its provenance is explicit.
    let summaryTurn (condensed: Block list) : Turn =
        { role = User(Sender "(earlier)"); content = Text marker :: condensed; reasoning = None }

    // the fixed render cost of the summary marker (computed from assemble, so it never drifts)
    let private labelLen = Assemble.turnLength (summaryTurn [])

    // clamp a block list's text to `budget` chars (truncate the overflow; images pass through) — bounds the
    // condensation itself, lossless underneath (the verbatim source stays in the ledger; recall reaches it).
    let rec private clampBlocks budget acc blocks =
        match blocks with
        | [] -> List.rev acc
        | (Image _ as b) :: rest -> clampBlocks budget (b :: acc) rest
        | Text t :: rest when t.Length <= budget -> clampBlocks (budget - t.Length) (Text t :: acc) rest
        | Text _ :: _ when budget <= 0 -> List.rev acc
        | Text t :: _ -> List.rev (Text(t.Substring(0, budget)) :: acc) // may end on a lone surrogate — cosmetic only; the bound holds and the verbatim source stays in the ledger
        | other :: rest -> clampBlocks budget (other :: acc) rest // a condensation is text/image; pass anything else through defensively

    // The neutral prompt that asks the autonomic mind to condense a span of the transcript. It steers nothing about the
    // mind's disposition: it requests a faithful, brief, additive-free condensation that preserves the active thread AND
    // the concrete locators (names, ids, dates, paths, figures, short quotes) that keep the condensed detail findable via
    // recall — so the summary doubles as an index into the verbatim past, not only working continuity. Retaining a
    // locator is a faithfulness instruction, not a disposition: it biases nothing about temperament, engagement, or
    // retention; it only keeps the handles the model would need to direct an exact recall past the condensation.
    let condensePrompt (span: Turn list) : Prompt =
        let instruction =
            "Condense the transcript below into a faithful, neutral condensation that preserves the active thread "
            + "(the current plan, progress, and any open task), and preserves verbatim the concrete locators in the "
            + "source that would be needed to find a detail again later — such as names, identifiers, dates, file paths, "
            + "figures, and short exact quotations. Keep it brief. Add nothing that is not present; do not advise, judge, "
            + "or editorialize. Output only the condensation."
        // system = the directive; recent = the transcript span to condense (the adapter lays it out as native turns);
        // catalog empty so the adapter offers NO tools — the autonomic condensation only produces text, never acts.
        { system = [ Text instruction ]
          recent = span
          catalog = { tools = [] } }

    // Take the newest turns (iterate newest→older) whose render fits `budget`; prepending yields oldest-first order.
    let rec private takeFit budget acc used items =
        match items with
        | t :: older ->
            let l = Assemble.turnLength t
            if used + l <= budget then takeFit budget (t :: acc) (used + l) older else acc
        | [] -> acc

    // Condense `recent` to fit `headroom`: keep the newest turns verbatim (always at least the newest one), fold the
    // older prefix into one clamped summary Turn. Already fits → unchanged (no condenser call). No room for a
    // condensation → returned as-is (assemble's trim is the final bound). `condense` [] → the mechanical marker.
    let apply (condense: Turn list -> Task<Block list>) (headroom: int) (recent: Turn list) : Task<Turn list> =
        task {
            if Assemble.turnsLength recent <= headroom then
                return recent
            else
                // always keep the newest turn verbatim (the live working thread); add older ones up to ~2/3, leaving room for the condensation
                let keptTail =
                    match List.rev recent with
                    | [] -> []
                    | newest :: older -> takeFit (headroom * 2 / 3) [ newest ] (Assemble.turnLength newest) older
                let prefix = recent |> List.truncate (List.length recent - List.length keptTail)
                // clamp the condensation so the whole compressed tail fits headroom → the reflex can't re-fire on static content
                let condensedBudget = headroom - labelLen - Assemble.turnsLength keptTail
                if List.isEmpty prefix || condensedBudget <= 0 then
                    return recent
                else
                    let! produced = condense prefix
                    let produced = if List.isEmpty produced then [ Text fallbackMarker ] else produced
                    return summaryTurn (clampBlocks condensedBudget [] produced) :: keptTail
        }
