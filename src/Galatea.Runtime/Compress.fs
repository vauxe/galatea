namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

// The body's autonomic working-context reflex (ARCHITECTURE § The derivation). When the recent tail outgrows the
// attention window, it condenses the OLDER overflow into one `Compressed` moment and keeps the newest tail VERBATIM
// (the live working thread). Three bounds the design forces: lossless underneath (never journaled, rebuilt verbatim on
// restart; `recall` reaches the source past any condensation), never overrides (emits no effect, sets nothing), neutral
// (the condenser only condenses, never toward a disposition). A conditional reflex (fires only when the window
// fills), never invoked by the mind; the condenser is the rented Mind, and on no answer a mechanical marker (still lossless).
module Compress =

    [<Literal>]
    let private fallbackMarker = "(earlier context condensed — recall to retrieve it verbatim)"

    // the fixed render cost of a Compressed moment's label (computed from assemble, so it never drifts)
    let private labelLen = Assemble.partsLength (Assemble.renderMoments [ Compressed [] ])

    // clamp a part list's text to `budget` chars (truncate the overflow; images pass through) — bounds the condensation
    // itself, lossless underneath (the verbatim source stays in the ledger; recall reaches it).
    let rec private clampParts budget acc parts =
        match parts with
        | [] -> List.rev acc
        | (Image _ as p) :: rest -> clampParts budget (p :: acc) rest
        | Text t :: rest when t.Length <= budget -> clampParts (budget - t.Length) (Text t :: acc) rest
        | Text _ :: _ when budget <= 0 -> List.rev acc
        | Text t :: _ -> List.rev (Text(t.Substring(0, budget)) :: acc) // may end on a lone surrogate — cosmetic only; the bound holds and the verbatim source stays in the ledger

    // The neutral prompt that asks the autonomic mind to condense a span of the transcript. It steers nothing about
    // the mind: it requests a faithful, brief, additive-free condensation that preserves the active thread — and nothing more.
    let condensePrompt (moments: Moment list) : Prompt =
        let instruction =
            "Condense the transcript below into a faithful, neutral condensation that preserves the active thread "
            + "(the current plan, progress, and any open task). Keep it brief. Add nothing that is not present; "
            + "do not advise, judge, or editorialize. Output only the condensation."
        // system = the directive; recent = the transcript span to condense (the adapter lays it out as native turns);
        // catalog empty so the adapter offers NO tools — the autonomic condensation only produces text, never acts.
        { system = [ Text instruction ]
          recent = moments
          catalog = { tools = [] } }

    // Take the newest moments (iterate newest→older) whose render fits `budget`; prepending yields oldest-first order.
    // Module-level (not inside the task CE) so the recursion stays statically compilable.
    let rec private takeFit budget acc used items =
        match items with
        | m :: older ->
            let l = Assemble.partsLength (Assemble.renderMoments [ m ])
            if used + l <= budget then takeFit budget (m :: acc) (used + l) older else acc
        | [] -> acc

    let private len (moments: Moment list) = Assemble.partsLength (Assemble.renderMoments moments)

    // Condense `recent` to fit `headroom`: keep the newest moments verbatim (always at least the newest one), fold the
    // older prefix into one clamped `Compressed` moment. Already fits → unchanged (no condenser call). No room for a
    // condensation → returned as-is (assemble's trim is the final bound). `condense` []  → the mechanical marker.
    let apply (condense: Moment list -> Task<Part list>) (headroom: int) (recent: Moment list) : Task<Moment list> =
        task {
            if len recent <= headroom then
                return recent
            else
                // always keep the newest moment verbatim (the live working thread); add older ones up to ~2/3, leaving room for the condensation
                let keptTail =
                    match List.rev recent with
                    | [] -> []
                    | newest :: older -> takeFit (headroom * 2 / 3) [ newest ] (len [ newest ]) older
                let prefix = recent |> List.truncate (List.length recent - List.length keptTail)
                // clamp the condensation so the whole compressed tail fits headroom → the reflex can't re-fire on static content
                let condensedBudget = headroom - labelLen - len keptTail
                if List.isEmpty prefix || condensedBudget <= 0 then
                    return recent
                else
                    let! produced = condense prefix
                    let produced = if List.isEmpty produced then [ Text fallbackMarker ] else produced
                    return Compressed(clampParts condensedBudget [] produced) :: keptTail
        }
