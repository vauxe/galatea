namespace Galatea.App

open System.IO

/// The operator's non-harm floor (D4) — care itself stays *emergent*, never a system property; this is only a
/// **negative floor**: keep real-world help reachable for a vulnerable person, as **availability, not
/// surveillance**. It is a standing, transparent system `Notice` surfaced by the face (rendered as not-her) —
/// **never** a per-perception distress classifier reading her words, never injected into her prompt, never an
/// `Express` from `decide`. She may point someone to it, or not, by her own emergent choice.
///
/// A built-in default ships so the floor always exists; an optional `help-notice.md` in the working directory
/// replaces it (localize crisis resources for your jurisdiction). An empty file opts out — the operator's call,
/// and their liability (D8: they own the deployment).
module AvailableHelp =

    let private builtin =
        "You're speaking with an AI — she is not a person and not a substitute for human help. "
        + "If you or someone else may be in danger or in crisis, please reach a real person now: your local "
        + "emergency number, or a crisis line in your area."

    /// The standing notice text: the contents of `help-notice.md` if present (trimmed), else the built-in
    /// default; `None` when an operator has emptied the file to opt out. Pure-ish (one file read) and testable.
    let load (cwd: string) : string option =
        let p = Path.Combine(cwd, "help-notice.md")
        // A corrupt/unreadable operator file falls back to the built-in floor rather than crashing wake or
        // silently dropping it — the floor is the one artifact whose point is to be reliably present.
        let text =
            if File.Exists p then
                try File.ReadAllText(p).Trim() with _ -> builtin
            else
                builtin
        if text = "" then None else Some text
