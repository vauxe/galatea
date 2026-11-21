namespace Galatea.App.Common

open System.Text

module UnicodeText =

    let prefixUtf8Bytes maximum (text: string) =
        let result = StringBuilder()
        let mutable remaining = max 0L maximum
        let mutable runes = text.EnumerateRunes()
        let mutable collecting = true

        while collecting && runes.MoveNext() do
            let rune = runes.Current
            let bytes = int64 rune.Utf8SequenceLength

            if bytes > remaining then
                collecting <- false
            else
                result.Append(rune.ToString()) |> ignore
                remaining <- remaining - bytes

        result.ToString()

    let scalarCount (text: string) =
        let mutable offset = 0
        let mutable count = 0

        while offset < text.Length do
            let scalar = Rune.GetRuneAt(text, offset)
            offset <- offset + scalar.Utf16SequenceLength
            count <- count + 1

        count

    let prefixScalars count (text: string) =
        let target = max 0 count
        let mutable offset = 0
        let mutable seen = 0

        while offset < text.Length && seen < target do
            let scalar = Rune.GetRuneAt(text, offset)
            offset <- offset + scalar.Utf16SequenceLength
            seen <- seen + 1

        text.Substring(0, offset)
