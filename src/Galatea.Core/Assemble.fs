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

    let private render = renderMoments

    let private toolLine (s: ToolSchema) =
        let (ToolRef t) = s.tool
        t + " — " + s.description

    let private len = partsLength

    // Trim text parts to a char budget, KEEPING THE NEWEST (recent is oldest-first, so a recency view must drop the
    // oldest, never the newest). Consume the budget from the newest end; the oldest part that crosses the boundary is
    // truncated; images pass through. (A backwards trim that kept the oldest would crush the live working thread — the
    // message being responded to — when the window is tight.)
    let private trim budget parts =
        let rec loop acc rem ps = // ps is newest-first; prepending builds acc oldest-first
            match ps with
            | [] -> acc
            | (Image _ as p) :: rest -> loop (p :: acc) rem rest
            | Text t :: rest when t.Length <= rem -> loop (Text t :: acc) (rem - t.Length) rest
            | Text t :: _ when rem > 0 -> Text(t.Substring(0, rem)) :: acc // the oldest partially-kept moment
            | _ -> acc
        loop [] budget (List.rev parts)

    // The standing frame is two distinct givens, both furnished unconditionally and NEVER trimmed: the constitution
    // (the seeded given, the spine) and the standing self (grown, self-authored, revisable by the mind). Recent (volatile)
    // is trimmed to whatever char budget the two leave. An empty given omits its section — never a blank header.
    let assemble (budget: Budget) (constitution: Part list) (standingSelf: Part list) (recent: Moment list) (catalog: ToolCatalog) : Prompt =
        let recentParts = render recent
        let left = max 0 (budget.chars - len constitution - len standingSelf) // the givens kept whole; recent trimmed
        let tools =
            match catalog.tools with
            | [] -> []
            | ts -> [ { label = "Tools"; parts = [ Text (ts |> List.map toolLine |> String.concat "\n") ] } ]
        let givens =
            [ if not (List.isEmpty constitution) then { label = "Constitution"; parts = constitution }
              if not (List.isEmpty standingSelf) then { label = "StandingSelf"; parts = standingSelf } ]
        { sections =
            tools
            @ givens
            @ [ { label = "Recent"; parts = trim left recentParts } ] }
