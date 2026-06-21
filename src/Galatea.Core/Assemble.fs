namespace Galatea.Core

// Pure: furnish a finite attention view from the frame (her constitution-given standing self) + the recent tail
// + the catalog, trimmed to the real window. Reads no State; the shell supplies the inputs.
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
        | Remembered item -> Text "[memory] " :: item.content

    let private render moments = moments |> List.collect partsOf

    let private toolLine (s: ToolSchema) =
        let (ToolRef t) = s.tool
        t + " — " + s.description

    let private len parts =
        parts |> List.sumBy (function Text t -> t.Length | Image _ -> 0)

    // trim text parts to a char budget (oldest first), passing images through
    let private trim budget parts =
        let rec loop acc rem ps =
            match ps with
            | [] -> List.rev acc
            | Image _ as p :: rest -> loop (p :: acc) rem rest
            | Text t :: rest when t.Length <= rem -> loop (Text t :: acc) (rem - t.Length) rest
            | Text t :: rest -> loop (Text (t.Substring(0, max 0 rem)) :: acc) 0 rest
        loop [] budget parts

    // frame = the constitution-given parts (later also her standing self) — her spine, furnished unconditionally and
    // NEVER trimmed; recent (volatile) is trimmed to whatever char budget the frame leaves.
    let assemble (budget: Budget) (frame: Part list) (recent: Moment list) (catalog: ToolCatalog) : Prompt =
        let recentParts = render recent
        let left = max 0 (budget.chars - len frame)   // the frame (stable) kept whole; recent (volatile) trimmed
        let tools =
            match catalog.tools with
            | [] -> []
            | ts -> [ { label = "Tools"; parts = [ Text (ts |> List.map toolLine |> String.concat "\n") ] } ]
        { sections =
            tools
            @ [ { label = "Constitution"; parts = frame }
                { label = "Recent"; parts = trim left recentParts } ] }
