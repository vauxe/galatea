namespace Galatea.Tui

open System
open System.Text

module internal TranscriptMath =
    let asciiWhitespace =
        function
        | ' '
        | '\t'
        | '\r'
        | '\n' -> true
        | _ -> false

    let isEscaped (source: string) index =
        let mutable start = index

        while start > 0 && source[start - 1] = '\\' do
            start <- start - 1

        (index - start) % 2 <> 0

    [<Struct>]
    type InlineSpan =
        {
            start: int
            finish: int
            bodyStart: int
            bodyEnd: int
        }

    let inlineSpans (source: string) (excluded: bool array) =
        let spans = ResizeArray<InlineSpan>()
        let mutable dollarEnd = -1
        let mutable parenEnd = -1

        // Looking backwards gives each opener its nearest eligible closer in linear time.
        for index = source.Length - 1 downto 0 do
            if excluded[index] || source[index] = '\n' || source[index] = '\r' then
                dollarEnd <- -1
                parenEnd <- -1
            elif source[index] = '$' && not (isEscaped source index) then
                let previous = if index > 0 then source[index - 1] else ' '
                let next = if index + 1 < source.Length then source[index + 1] else ' '

                if previous <> '$' && next <> '$' then
                    let opens = not (asciiWhitespace next)
                    let closes = not (asciiWhitespace previous) && not (Char.IsAsciiLetterOrDigit next)

                    if opens && dollarEnd > index + 1 then
                        spans.Add
                            {
                                start = index
                                finish = dollarEnd + 1
                                bodyStart = index + 1
                                bodyEnd = dollarEnd
                            }

                        dollarEnd <- -1
                    elif closes then
                        dollarEnd <- index
                    elif opens then
                        dollarEnd <- -1
            elif
                source[index] = '\\'
                && index + 1 < source.Length
                && not excluded[index + 1]
                && (source[index + 1] = '(' || source[index + 1] = ')')
                && not (isEscaped source index)
            then
                match source[index + 1] with
                | ')' -> parenEnd <- index
                | '(' when parenEnd > index + 2 ->
                    spans.Add
                        {
                            start = index
                            finish = parenEnd + 2
                            bodyStart = index + 2
                            bodyEnd = parenEnd
                        }

                    parenEnd <- -1
                | _ -> ()

        seq {
            let mutable through = 0

            for index = spans.Count - 1 downto 0 do
                let span = spans[index]

                if span.start >= through then
                    yield span
                    through <- span.finish
        }

    let private symbols =
        dict
            [
                "alpha", "α"
                "beta", "β"
                "gamma", "γ"
                "delta", "δ"
                "epsilon", "ϵ"
                "zeta", "ζ"
                "eta", "η"
                "theta", "θ"
                "iota", "ι"
                "kappa", "κ"
                "lambda", "λ"
                "mu", "μ"
                "nu", "ν"
                "xi", "ξ"
                "omicron", "ο"
                "pi", "π"
                "rho", "ρ"
                "sigma", "σ"
                "tau", "τ"
                "upsilon", "υ"
                "phi", "ϕ"
                "chi", "χ"
                "psi", "ψ"
                "omega", "ω"
                "Alpha", "Α"
                "Beta", "Β"
                "Gamma", "Γ"
                "Delta", "Δ"
                "Epsilon", "Ε"
                "Zeta", "Ζ"
                "Eta", "Η"
                "Theta", "Θ"
                "Iota", "Ι"
                "Kappa", "Κ"
                "Lambda", "Λ"
                "Mu", "Μ"
                "Nu", "Ν"
                "Xi", "Ξ"
                "Omicron", "Ο"
                "Pi", "Π"
                "Rho", "Ρ"
                "Sigma", "Σ"
                "Tau", "Τ"
                "Upsilon", "Υ"
                "Phi", "Φ"
                "Chi", "Χ"
                "Psi", "Ψ"
                "Omega", "Ω"
                "varepsilon", "ε"
                "varphi", "φ"
                "vartheta", "ϑ"
                "varrho", "ϱ"
                "varsigma", "ς"
                "varpi", "ϖ"
                "varkappa", "ϰ"
                "times", "×"
                "cdot", "⋅"
                "div", "÷"
                "pm", "±"
                "mp", "∓"
                "le", "≤"
                "leq", "≤"
                "ge", "≥"
                "geq", "≥"
                "ne", "≠"
                "neq", "≠"
                "approx", "≈"
                "equiv", "≡"
                "cong", "≅"
                "sim", "∼"
                "simeq", "≃"
                "propto", "∝"
                "ll", "≪"
                "gg", "≫"
                "in", "∈"
                "notin", "∉"
                "ni", "∋"
                "subset", "⊂"
                "subseteq", "⊆"
                "supset", "⊃"
                "supseteq", "⊇"
                "cup", "∪"
                "cap", "∩"
                "setminus", "∖"
                "emptyset", "∅"
                "varnothing", "∅"
                "forall", "∀"
                "exists", "∃"
                "nexists", "∄"
                "neg", "¬"
                "lnot", "¬"
                "land", "∧"
                "wedge", "∧"
                "lor", "∨"
                "vee", "∨"
                "top", "⊤"
                "bot", "⊥"
                "to", "→"
                "rightarrow", "→"
                "leftarrow", "←"
                "leftrightarrow", "↔"
                "Rightarrow", "⇒"
                "implies", "⇒"
                "Leftarrow", "⇐"
                "Leftrightarrow", "⇔"
                "iff", "⇔"
                "mapsto", "↦"
                "uparrow", "↑"
                "downarrow", "↓"
                "infty", "∞"
                "partial", "∂"
                "nabla", "∇"
                "sum", "∑"
                "prod", "∏"
                "coprod", "∐"
                "int", "∫"
                "iint", "∬"
                "iiint", "∭"
                "oint", "∮"
                "dots", "…"
                "ldots", "…"
                "cdots", "⋯"
                "vdots", "⋮"
                "ddots", "⋱"
                "angle", "∠"
                "perp", "⊥"
                "parallel", "∥"
                "deg", "°"
                "degree", "°"
                "prime", "′"
                "hbar", "ℏ"
                "ell", "ℓ"
                "Re", "ℜ"
                "Im", "ℑ"
                "aleph", "ℵ"
                "langle", "⟨"
                "rangle", "⟩"
                "lfloor", "⌊"
                "rfloor", "⌋"
                "lceil", "⌈"
                "rceil", "⌉"
                "|", "‖"
                "{", "{"
                "}", "}"
                "%", "%"
                "_", "_"
                "&", "&"
                "#", "#"
                "$", "$"
                ",", " "
                ";", " "
                ":", " "
                " ", " "
                "quad", " "
                "qquad", "  "
                "!", ""
            ]

    let private superscript =
        dict
            [
                '0', '⁰'
                '1', '¹'
                '2', '²'
                '3', '³'
                '4', '⁴'
                '5', '⁵'
                '6', '⁶'
                '7', '⁷'
                '8', '⁸'
                '9', '⁹'
                '+', '⁺'
                '-', '⁻'
                '=', '⁼'
                '(', '⁽'
                ')', '⁾'
                'a', 'ᵃ'
                'b', 'ᵇ'
                'c', 'ᶜ'
                'd', 'ᵈ'
                'e', 'ᵉ'
                'f', 'ᶠ'
                'g', 'ᵍ'
                'h', 'ʰ'
                'i', 'ⁱ'
                'j', 'ʲ'
                'k', 'ᵏ'
                'l', 'ˡ'
                'm', 'ᵐ'
                'n', 'ⁿ'
                'o', 'ᵒ'
                'p', 'ᵖ'
                'r', 'ʳ'
                's', 'ˢ'
                't', 'ᵗ'
                'u', 'ᵘ'
                'v', 'ᵛ'
                'w', 'ʷ'
                'x', 'ˣ'
                'y', 'ʸ'
                'z', 'ᶻ'
                'A', 'ᴬ'
                'B', 'ᴮ'
                'D', 'ᴰ'
                'E', 'ᴱ'
                'G', 'ᴳ'
                'H', 'ᴴ'
                'I', 'ᴵ'
                'J', 'ᴶ'
                'K', 'ᴷ'
                'L', 'ᴸ'
                'M', 'ᴹ'
                'N', 'ᴺ'
                'O', 'ᴼ'
                'P', 'ᴾ'
                'R', 'ᴿ'
                'T', 'ᵀ'
                'U', 'ᵁ'
                'V', 'ⱽ'
                'W', 'ᵂ'
                'α', 'ᵅ'
                'β', 'ᵝ'
                'γ', 'ᵞ'
                'δ', 'ᵟ'
                'ε', 'ᵋ'
                'ϵ', 'ᵋ'
                'θ', 'ᶿ'
                'ι', 'ᶥ'
                'ɩ', 'ᶥ'
                'φ', 'ᵠ'
                'ϕ', 'ᵠ'
                'χ', 'ᵡ'
            ]

    let private subscript =
        dict
            [
                '0', '₀'
                '1', '₁'
                '2', '₂'
                '3', '₃'
                '4', '₄'
                '5', '₅'
                '6', '₆'
                '7', '₇'
                '8', '₈'
                '9', '₉'
                '+', '₊'
                '-', '₋'
                '=', '₌'
                '(', '₍'
                ')', '₎'
                'a', 'ₐ'
                'e', 'ₑ'
                'h', 'ₕ'
                'i', 'ᵢ'
                'j', 'ⱼ'
                'k', 'ₖ'
                'l', 'ₗ'
                'm', 'ₘ'
                'n', 'ₙ'
                'o', 'ₒ'
                'p', 'ₚ'
                'r', 'ᵣ'
                's', 'ₛ'
                't', 'ₜ'
                'u', 'ᵤ'
                'v', 'ᵥ'
                'x', 'ₓ'
                'β', 'ᵦ'
                'γ', 'ᵧ'
                'ρ', 'ᵨ'
                'φ', 'ᵩ'
                'ϕ', 'ᵩ'
                'χ', 'ᵪ'
            ]

    let private script (alphabet: Collections.Generic.IDictionary<char, char>) (text: string) =
        let mapped = Array.zeroCreate text.Length
        let mutable index = 0
        let mutable valid = true

        while valid && index < text.Length do
            match alphabet.TryGetValue text[index] with
            | true, value ->
                mapped[index] <- value
                index <- index + 1
            | false, _ -> valid <- false

        if valid && index > 0 then Some(String mapped) else None

    let private argument text =
        if text <> "" && Seq.forall Char.IsLetterOrDigit text then
            text
        else
            "(" + text + ")"

    let render (source: string) =
        let mutable index = 0

        let at ch =
            index < source.Length && source[index] = ch

        let raw start = source.Substring(start, index - start)

        let skipSpaces () =
            while index < source.Length && asciiWhitespace source[index] do
                index <- index + 1

        let rec sequence depth closing =
            let result = StringBuilder()

            while index < source.Length && (depth = 0 || not (at closing)) do
                let text =
                    match source[index] with
                    | '^'
                    | '_' as marker ->
                        let start = index
                        index <- index + 1
                        let grouped = at '{'

                        let value =
                            if grouped then
                                group depth '}' true
                            elif index < source.Length && not (at closing) && not (asciiWhitespace source[index]) then
                                Some(atom depth)
                            else
                                None

                        match value with
                        | Some value ->
                            let alphabet = if marker = '^' then superscript else subscript

                            script alphabet value
                            |> Option.defaultWith (fun () ->
                                if grouped then
                                    string<char> marker + "(" + value + ")"
                                else
                                    string<char> marker + value)
                        | None -> raw start
                    | _ -> atom depth

                result.Append(text) |> ignore

            result.ToString()

        and group depth closing convert =
            let start = index
            let opening = source[index]
            index <- index + 1

            let value =
                if convert && depth < 32 then
                    sequence (depth + 1) closing
                else
                    let bodyStart = index
                    let mutable nesting = 1

                    while index < source.Length && (nesting > 1 || not (at closing)) do
                        if at '\\' && index + 1 < source.Length then
                            index <- index + 2
                        else
                            if at opening then
                                nesting <- nesting + 1
                            elif at closing then
                                nesting <- nesting - 1

                            index <- index + 1

                    if convert then
                        source.Substring(start, index - start + (if at closing then 1 else 0))
                    else
                        source.Substring(bodyStart, index - bodyStart)

            if at closing then
                index <- index + 1
                Some value
            else
                None

        and atom depth =
            let start = index

            match source[index] with
            | '{' -> group depth '}' true |> Option.defaultWith (fun () -> raw start)
            | '\\' ->
                index <- index + 1
                let nameStart = index

                if index < source.Length then
                    if Char.IsAsciiLetter source[index] then
                        while index < source.Length && Char.IsAsciiLetter source[index] do
                            index <- index + 1
                    else
                        index <- index + Globalization.StringInfo.GetNextTextElementLength(source, index)

                let name = raw nameStart

                let requiredGroup convert =
                    let previous = index
                    skipSpaces ()

                    if at '{' then
                        group depth '}' convert
                    else
                        index <- previous
                        None

                match name with
                | "frac"
                | "dfrac"
                | "tfrac" ->
                    requiredGroup true
                    |> Option.bind (fun numerator ->
                        requiredGroup true
                        |> Option.map (fun denominator -> argument numerator + "/" + argument denominator))
                    |> Option.defaultWith (fun () -> raw start)
                | "sqrt" ->
                    let previous = index
                    skipSpaces ()

                    if at '[' then
                        group depth ']' true
                        |> Option.bind (fun degree ->
                            requiredGroup true
                            |> Option.map (fun radicand ->
                                match script superscript degree with
                                | Some power -> power + "√(" + radicand + ")"
                                | None -> "root(" + degree + ", " + radicand + ")"))
                        |> Option.defaultWith (fun () -> raw start)
                    else
                        index <- previous

                        requiredGroup true
                        |> Option.map (fun radicand -> "√" + argument radicand)
                        |> Option.defaultWith (fun () -> raw start)
                | "text"
                | "mathrm"
                | "mathbf"
                | "mathit"
                | "mathsf"
                | "mathtt"
                | "operatorname" -> requiredGroup (name <> "text") |> Option.defaultWith (fun () -> raw start)
                | "mathbb" ->
                    match requiredGroup true with
                    | Some "R" -> "ℝ"
                    | Some "N" -> "ℕ"
                    | Some "Z" -> "ℤ"
                    | Some "Q" -> "ℚ"
                    | Some "C" -> "ℂ"
                    | _ -> raw start
                | "sin"
                | "cos"
                | "tan"
                | "cot"
                | "sec"
                | "csc"
                | "arcsin"
                | "arccos"
                | "arctan"
                | "sinh"
                | "cosh"
                | "tanh"
                | "log"
                | "ln"
                | "exp"
                | "lim"
                | "max"
                | "min"
                | "sup"
                | "inf"
                | "det"
                | "dim"
                | "ker"
                | "arg"
                | "gcd"
                | "mod" -> name
                | "bmod" -> "mod"
                | "pmod" ->
                    let nameEnd = index

                    requiredGroup true
                    |> Option.map (fun value -> "(mod " + value + ")")
                    |> Option.defaultWith (fun () -> if index = nameEnd then "mod" else raw start)
                | "left"
                | "right" ->
                    skipSpaces ()

                    if at '.' then
                        index <- index + 1

                    ""
                | _ ->
                    match symbols.TryGetValue name with
                    | true, value -> value
                    | false, _ ->
                        while at '{' do
                            group depth '}' false |> ignore

                        raw start
            | _ ->
                let length = Globalization.StringInfo.GetNextTextElementLength(source, index)
                index <- index + length
                raw start

        // A physical line has no enclosing delimiter.
        sequence 0 '\n'
