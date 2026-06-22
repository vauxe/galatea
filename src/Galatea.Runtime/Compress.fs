namespace Galatea.Runtime

open System.Threading.Tasks
open Galatea.Core

// The body's autonomic working-context reflex (ARCHITECTURE § The derivation). When her recent tail outgrows the
// attention window, `compress` condenses the OLDER overflow into one `Compressed` moment and keeps the newest tail
// VERBATIM — her live working thread (the plan she is on, progress, an open task). It is honest by three bounds the
// design forces, none of which this code may break:
//   • lossless underneath — the ledger keeps every event and `recall` reaches the verbatim source past any summary;
//     compress is ephemeral frame-prep, never journaled, rebuilt verbatim on restart, so it can never lose anything.
//   • never overrides — it only prepares the view; it emits no effect, sets nothing, and leaves her cognition free.
//   • neutral — the summarizer is asked only to condense faithfully, never toward a disposition (a biased summary
//     would be a counterfeit self, the one thing the body must not grow).
// It is a CONDITIONAL reflex (fires only when the window fills), not a per-turn step, and she never calls it — the
// body runs it. The summarizer MAY be the rented Mind (autonomic, non-deliberative — distinct from her `Think`); a
// smaller dedicated model is a later substrate choice. If the summarizer yields nothing (e.g. the Mind is
// unreachable), compress falls back to a mechanical marker — still lossless, never a fabricated summary.
module Compress =

    [<Literal>]
    let private fallbackMarker = "(earlier context condensed — recall to retrieve it verbatim)"

    // the fixed render cost of a Compressed moment's label (computed from assemble, so it never drifts)
    let private labelLen = Assemble.partsLength (Assemble.renderMoments [ Compressed [] ])

    // clamp a part list's text to `budget` chars (truncate the overflow; images pass through) — bounds the summary
    // itself, lossless underneath (the verbatim source stays in the ledger; recall reaches it).
    let rec private clampParts budget acc parts =
        match parts with
        | [] -> List.rev acc
        | (Image _ as p) :: rest -> clampParts budget (p :: acc) rest
        | Text t :: rest when t.Length <= budget -> clampParts (budget - t.Length) (Text t :: acc) rest
        | Text _ :: _ when budget <= 0 -> List.rev acc
        | Text t :: _ -> List.rev (Text(t.Substring(0, budget)) :: acc) // may end on a lone surrogate — cosmetic only; the bound holds and the verbatim source stays in the ledger

    // The neutral prompt that asks the autonomic mind to condense a span of her transcript. It steers nothing about
    // her: it requests a faithful, brief, additive-free summary that preserves the active thread — and nothing more.
    let summaryPrompt (moments: Moment list) : Prompt =
        let instruction =
            "Condense the transcript below into a faithful, neutral summary that preserves the active thread "
            + "(the current plan, progress, and any open task). Keep it brief. Add nothing that is not present; "
            + "do not advise, judge, or editorialize. Output only the summary."
        { sections =
            [ { label = "Task"; parts = [ Text instruction ] }
              { label = "Transcript"; parts = Assemble.renderMoments moments } ] }

    // Take the newest moments (iterate newest→older) whose render fits `budget`; prepending yields oldest-first order.
    // Module-level (not inside the task CE) so the recursion stays statically compilable.
    let rec private takeFit budget acc used items =
        match items with
        | m :: older ->
            let l = Assemble.partsLength (Assemble.renderMoments [ m ])
            if used + l <= budget then takeFit budget (m :: acc) (used + l) older else acc
        | [] -> acc

    let private len (moments: Moment list) = Assemble.partsLength (Assemble.renderMoments moments)

    // Condense `recent` to fit `headroom` chars: keep the newest moments verbatim (always at least the newest one),
    // fold the older prefix into one `Compressed` moment via `summarize`, clamped so the whole tail still fits. Fits
    // already → returned unchanged (the reflex does not fire — no summarizer call). No room for a summary (the newest
    // alone overflows, or the kept tail already fills the window) → returned as-is, assemble's trim being the final
    // bound. `summarize` returning [] → a mechanical marker. Pure but for the injected `summarize` (unit-testable).
    let apply (summarize: Moment list -> Task<Part list>) (headroom: int) (recent: Moment list) : Task<Moment list> =
        task {
            if len recent <= headroom then
                return recent // it fits — the reflex does not fire (no summarizer call)
            else
                // Keep the NEWEST moment verbatim unconditionally (her live working thread is never summarized away),
                // plus older ones while they fit in two-thirds of the window — leaving room for the condensed prefix.
                let keptTail =
                    match List.rev recent with
                    | [] -> []
                    | newest :: older -> takeFit (headroom * 2 / 3) [ newest ] (len [ newest ]) older
                let prefix = recent |> List.truncate (List.length recent - List.length keptTail)
                // Room the summary may occupy so the WHOLE compressed tail still fits `headroom` — this keeps the reflex
                // conditional (it cannot re-fire on static content) without losing anything (the verbatim stays in the
                // ledger). No room (the kept tail already fills the window) → leave it to assemble's mechanical trim.
                let summaryBudget = headroom - labelLen - len keptTail
                if List.isEmpty prefix || summaryBudget <= 0 then
                    return recent
                else
                    let! produced = summarize prefix
                    let produced = if List.isEmpty produced then [ Text fallbackMarker ] else produced
                    return Compressed(clampParts summaryBudget [] produced) :: keptTail
        }
