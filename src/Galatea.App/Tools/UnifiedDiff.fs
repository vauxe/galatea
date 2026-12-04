namespace Galatea.App.Tools

open System
open System.Collections.Generic
open System.Text

module internal UnifiedDiff =
    let private context = 3
    let private maxD = 2_000
    let private maxLines = 50_000

    type private Line =
        | Equal of string
        | Removed of string
        | Added of string

    let private nextLine (text: string) (start: int) ending =
        let newline = text.IndexOf('\n', start, ending - start)
        if newline < 0 then ending else newline + 1

    let private previousLine (text: string) start ending =
        let last = ending - (if text[ending - 1] = '\n' then 2 else 1)

        if last < start then
            start
        else
            max start (text.LastIndexOf('\n', last, last - start + 1) + 1)

    let private lines (text: string) start ending limit =
        let result = ResizeArray<string>()
        let mutable index = start

        while index < ending && result.Count < limit do
            let next = nextLine text index ending
            result.Add(text.Substring(index, next - index))
            index <- next

        if index = ending then Some(result.ToArray()) else None

    let private countLines text start ending =
        let mutable index = start
        let mutable count = 0

        while index < ending do
            index <- nextLine text index ending
            count <- count + 1

        count

    let private commonEdges (before: string) (after: string) =
        let mutable prefixLines = 0
        let mutable prefixEnd = 0
        let mutable sharing = true

        while sharing && prefixEnd < before.Length && prefixEnd < after.Length do
            let oldNext = nextLine before prefixEnd before.Length
            let newNext = nextLine after prefixEnd after.Length

            sharing <-
                oldNext = newNext
                && before
                    .AsSpan(prefixEnd, oldNext - prefixEnd)
                    .SequenceEqual(after.AsSpan(prefixEnd, newNext - prefixEnd))

            if sharing then
                prefixLines <- prefixLines + 1
                prefixEnd <- oldNext

        let mutable suffixLines = 0
        let mutable beforeEnd = before.Length
        let mutable afterEnd = after.Length
        sharing <- true

        while sharing && beforeEnd > prefixEnd && afterEnd > prefixEnd do
            let oldStart = previousLine before prefixEnd beforeEnd
            let newStart = previousLine after prefixEnd afterEnd

            sharing <-
                before.AsSpan(oldStart, beforeEnd - oldStart).SequenceEqual(after.AsSpan(newStart, afterEnd - newStart))

            if sharing then
                suffixLines <- suffixLines + 1
                beforeEnd <- oldStart
                afterEnd <- newStart

        prefixLines, prefixEnd, beforeEnd, afterEnd, suffixLines

    let private myers (before: string array) (after: string array) =
        let n, m = before.Length, after.Length
        let limit = min maxD (n + m)

        if abs (n - m) > limit then
            None
        else
            let ids = Dictionary<string, int>(StringComparer.Ordinal)

            let identify line =
                match ids.TryGetValue line with
                | true, id -> id
                | _ ->
                    let id = ids.Count
                    ids.Add(line, id)
                    id

            let oldIds = Array.map identify before
            let newIds = Array.map identify after
            let trace = ResizeArray<int array>()
            let mutable distance = 0
            let mutable found = false

            let down (previous: int array) k d =
                k = -d
                || (k <> d && previous[(k - 1 + d - 1) / 2] < previous[(k + 1 + d - 1) / 2])

            let at (previous: int array) k d = previous[(k + d) / 2]

            while not found && distance <= limit do
                let d = distance
                let current = Array.zeroCreate (d + 1)

                for index = 0 to d do
                    if not found then
                        let k = 2 * index - d

                        let mutable x =
                            if d = 0 then
                                0
                            elif down trace[d - 1] k d then
                                at trace[d - 1] (k + 1) (d - 1)
                            else
                                at trace[d - 1] (k - 1) (d - 1) + 1

                        let mutable y = x - k

                        while x < n && y < m && oldIds[x] = newIds[y] do
                            x <- x + 1
                            y <- y + 1

                        current[index] <- x
                        found <- x >= n && y >= m

                trace.Add current
                distance <- d + 1

            if not found then
                None
            else
                let reversed = ResizeArray<Line>()
                let mutable x, y = n, m

                for d = distance - 1 downto 1 do
                    let k = x - y
                    let previous = trace[d - 1]
                    let insertion = down previous k d
                    let previousK = if insertion then k + 1 else k - 1
                    let previousX = at previous previousK (d - 1)
                    let previousY = previousX - previousK

                    while x > previousX && y > previousY do
                        x <- x - 1
                        y <- y - 1
                        reversed.Add(Equal before[x])

                    if insertion then
                        reversed.Add(Added after[previousY])
                    else
                        reversed.Add(Removed before[previousX])

                    x <- previousX
                    y <- previousY

                while x > 0 do
                    x <- x - 1
                    reversed.Add(Equal before[x])

                Some(reversed.ToArray() |> Array.rev)

    let private appendHeader (output: StringBuilder) oldOffset oldCount newOffset newCount =
        let oldLine = oldOffset + (if oldCount = 0 then 0 else 1)
        let newLine = newOffset + (if newCount = 0 then 0 else 1)

        output.Append($"@@ -%d{oldLine},%d{oldCount} +%d{newLine},%d{newCount} @@\n")
        |> ignore

    let private appendLine (output: StringBuilder) (sign: char) (text: string) start ending =
        output.Append(sign).Append(text, start, ending - start) |> ignore

        if text[ending - 1] <> '\n' then
            output.Append("\n\\ No newline at end of file\n") |> ignore

    let private appendLines output sign text start ending =
        let mutable index = start

        while index < ending do
            let next = nextLine text index ending
            appendLine output sign text index next
            index <- next

    let private appendHunks (output: StringBuilder) (patch: Line array) offset =
        let mutable oldOffset = offset
        let mutable newOffset = oldOffset
        let mutable start = 0
        let mutable lastChange = -1

        let appendHunk ending =
            let mutable oldCount = 0
            let mutable newCount = 0

            for index = start to ending - 1 do
                match patch[index] with
                | Equal _ ->
                    oldCount <- oldCount + 1
                    newCount <- newCount + 1
                | Removed _ -> oldCount <- oldCount + 1
                | Added _ -> newCount <- newCount + 1

            appendHeader output oldOffset oldCount newOffset newCount

            for index = start to ending - 1 do
                let sign, line =
                    match patch[index] with
                    | Equal line -> ' ', line
                    | Removed line -> '-', line
                    | Added line -> '+', line

                appendLine output sign line 0 line.Length

            oldOffset <- oldOffset + oldCount
            newOffset <- newOffset + newCount
            start <- ending

        for index = 0 to patch.Length - 1 do
            match patch[index] with
            | Equal _ -> ()
            | _ ->
                if lastChange >= 0 && index - lastChange > 2 * context + 1 then
                    appendHunk (lastChange + context + 1)

                if lastChange < start then
                    let first = max start (index - context)
                    oldOffset <- oldOffset + first - start
                    newOffset <- newOffset + first - start
                    start <- first

                lastChange <- index

        if lastChange >= 0 then
            appendHunk (min patch.Length (lastChange + context + 1))

    let create (path: string) before after =
        let path = path.Replace('\r', '?').Replace('\n', '?').Replace('\t', '?')
        let output = StringBuilder($"--- a/%s{path}\n+++ b/%s{path}\n")

        let prefixLines, prefixEnd, beforeEnd, afterEnd, suffixLines =
            commonEdges before after

        if prefixEnd <> beforeEnd || prefixEnd <> afterEnd then
            let head = min prefixLines context
            let tail = min suffixLines context
            let mutable headStart = prefixEnd
            let mutable tailEnd = beforeEnd

            for _ in 1..head do
                headStart <- previousLine before 0 headStart

            for _ in 1..tail do
                tailEnd <- nextLine before tailEnd before.Length

            let offset = prefixLines - head

            let changes =
                lines before prefixEnd beforeEnd maxLines
                |> Option.bind (fun oldLines ->
                    lines after prefixEnd afterEnd (maxLines - oldLines.Length)
                    |> Option.bind (fun newLines ->
                        if oldLines.Length = 0 then
                            Some(Array.map Added newLines)
                        elif newLines.Length = 0 then
                            Some(Array.map Removed oldLines)
                        else
                            myers oldLines newLines))

            match changes with
            | Some changes ->
                let leading = lines before headStart prefixEnd head |> Option.get |> Array.map Equal
                let trailing = lines before beforeEnd tailEnd tail |> Option.get |> Array.map Equal
                appendHunks output (Array.concat [ leading; changes; trailing ]) offset
            | None ->
                let oldCount = head + countLines before prefixEnd beforeEnd + tail
                let newCount = head + countLines after prefixEnd afterEnd + tail
                appendHeader output offset oldCount offset newCount
                appendLines output ' ' before headStart prefixEnd
                appendLines output '-' before prefixEnd beforeEnd
                appendLines output '+' after prefixEnd afterEnd
                appendLines output ' ' before beforeEnd tailEnd

        output.ToString()
